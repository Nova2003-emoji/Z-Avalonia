using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ZCode.Host.Host;

namespace ZCode.Host.Storage;

/// <summary>
/// Task group organization store backed by <c>task_groups</c>, <c>task_group_members</c>,
/// <c>task_group_view_node_orders</c>, and <c>task_group_admissions</c> in <see cref="HostDatabase"/>.
/// Mirrors <c>zcode-core/src/taskgroups.rs</c> 1:1.
/// </summary>
public sealed class TaskGroupStore
{
    public const string CronGroupId = "zcode-default-group-cron";
    public const string OffPeakGroupId = "zcode-default-group-off-peak";

    private sealed record GroupRow(string Id, string Title, string Color, long CreatedAt, long UpdatedAt);
    private sealed record MemberRow(string GroupId, string WorkspaceKey, string TaskId, long? SortOrder);
    private sealed record OrderRow(string NodeType, string NodeKey, long SortOrder);

    private readonly HostDatabase _db;

    public TaskGroupStore(HostDatabase db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public byte[] ReadStructureJson()
    {
        using var conn = _db.Open();
        var groups = ReadGroups(conn);
        var groupIds = new HashSet<string>(groups.Select(g => g.Id), StringComparer.Ordinal);
        var members = ReadMembers(conn);
        var memberTaskKeys = new HashSet<string>(
            members.Select(m => FormatTaskNodeKey(m.WorkspaceKey, m.TaskId)),
            StringComparer.Ordinal);
        var rawOrder = ReadRootOrder(conn);

        var filteredOrder = new List<OrderRow>();
        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in rawOrder)
        {
            if (o.NodeType == "group")
            {
                if (!groupIds.Contains(o.NodeKey)) continue;
                seenGroups.Add(o.NodeKey);
                filteredOrder.Add(o);
            }
            else if (o.NodeType == "task")
            {
                if (memberTaskKeys.Contains(o.NodeKey)) continue;
                filteredOrder.Add(o);
            }
        }

        long nextSort = filteredOrder.Count > 0 ? filteredOrder[^1].SortOrder + 1 : 0;
        foreach (var g in groups)
        {
            if (seenGroups.Add(g.Id))
            {
                filteredOrder.Add(new OrderRow("group", g.Id, nextSort++));
            }
        }

        return InProcessHostDispatcher.WriteJsonObject(w =>
        {
            w.WritePropertyName("groups");
            w.WriteStartArray();
            foreach (var g in groups)
            {
                WriteGroup(w, g);
            }
            w.WriteEndArray();

            w.WritePropertyName("members");
            w.WriteStartArray();
            foreach (var m in members)
            {
                w.WriteStartObject();
                w.WriteString("groupId", m.GroupId);
                w.WriteString("workspaceKey", m.WorkspaceKey);
                w.WriteString("taskId", m.TaskId);
                if (m.SortOrder.HasValue) w.WriteNumber("sortOrder", m.SortOrder.Value);
                else w.WriteNull("sortOrder");
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WritePropertyName("order");
            w.WriteStartArray();
            foreach (var o in filteredOrder)
            {
                w.WriteStartObject();
                w.WriteString("type", o.NodeType);
                w.WriteString("key", o.NodeKey);
                w.WriteNumber("sortOrder", o.SortOrder);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        });
    }

    public byte[] SaveGroup(JsonElement? req)
    {
        using var conn = _db.Open();
        var now = HostDatabase.NowMs();
        string? existingId = HostDatabase.GetTrimmedString(req, "id");
        string? reqTitle = HostDatabase.GetTrimmedString(req, "title");
        string? reqColor = HostDatabase.GetTrimmedString(req, "color");

        using var tx = conn.BeginTransaction();
        GroupRow saved;
        if (existingId is not null)
        {
            var existing = ReadGroup(conn, tx, existingId)
                ?? throw HostRpcException.InvalidParams($"task-group.not-found: {existingId}");
            var title = reqTitle ?? existing.Title;
            var color = reqColor ?? existing.Color;
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE task_groups SET title=$t, color=$c, updated_at=$now WHERE group_id=$id;";
            upd.Parameters.AddWithValue("$t", title);
            upd.Parameters.AddWithValue("$c", color);
            upd.Parameters.AddWithValue("$now", now);
            upd.Parameters.AddWithValue("$id", existingId);
            upd.ExecuteNonQuery();
            saved = existing with { Title = title, Color = color, UpdatedAt = now };
        }
        else
        {
            var newId = $"tg-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():x}{Random.Shared.Next(0x1000, 0xFFFF):x}";
            var title = reqTitle ?? "New group";
            var color = reqColor ?? "gray";
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO task_groups(group_id, title, color, created_at, updated_at)
                VALUES($id, $t, $c, $now, $now);
                """;
            ins.Parameters.AddWithValue("$id", newId);
            ins.Parameters.AddWithValue("$t", title);
            ins.Parameters.AddWithValue("$c", color);
            ins.Parameters.AddWithValue("$now", now);
            ins.ExecuteNonQuery();

            // Prepend new group to root order
            var order = ReadRootOrder(conn, tx);
            order.Insert(0, new OrderRow("group", newId, 0));
            WriteRootOrder(conn, tx, order, now);
            saved = new GroupRow(newId, title, color, now, now);
        }

        tx.Commit();
        var buffer = new ArrayBufferWriter<byte>(160);
        using (var w = new Utf8JsonWriter(buffer))
            WriteGroup(w, saved);
        return buffer.WrittenSpan.ToArray();
    }

    public byte[] Ungroup(string groupId)
    {
        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        UngroupInternal(conn, tx, groupId, HostDatabase.NowMs());
        tx.Commit();
        return "{}"u8.ToArray();
    }

    public byte[] DeleteGroup(string groupId, bool deleteTasks)
    {
        if (deleteTasks)
            throw HostRpcException.TaskGroupError("task-group.tasks-not-deletable");
        if (string.IsNullOrWhiteSpace(groupId))
            throw HostRpcException.TaskGroupError("task-group.invalid-group");

        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        UngroupInternal(conn, tx, groupId, HostDatabase.NowMs());
        tx.Commit();
        return InProcessHostDispatcher.WriteJsonObject(w => w.WriteString("deleted", groupId));
    }

    public byte[] Move(JsonElement? req)
    {
        if (req is not { ValueKind: JsonValueKind.Object } obj)
            throw HostRpcException.TaskGroupError("task-group.invalid-input");

        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        MoveInside(conn, tx, obj, manual: true, HostDatabase.NowMs());
        tx.Commit();
        return "{}"u8.ToArray();
    }

    public byte[] Reorder(JsonElement? req)
    {
        if (req is not { ValueKind: JsonValueKind.Object } obj)
            throw HostRpcException.TaskGroupError("task-group.invalid-order");

        string? groupId = ExtractGroupId(obj, "groupId");
        var keys = ExtractOrderKeys(obj);
        if (keys.Count == 0)
            throw HostRpcException.TaskGroupError("task-group.invalid-order");

        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        var now = HostDatabase.NowMs();

        if (groupId is not null)
        {
            if (ReadGroup(conn, tx, groupId) is null)
                throw HostRpcException.TaskGroupError($"task-group.not-found: {groupId}");

            var members = ReadGroupMembers(conn, tx, groupId);
            var memberMap = new Dictionary<string, MemberRow>(StringComparer.Ordinal);
            foreach (var m in members)
                memberMap[FormatTaskNodeKey(m.WorkspaceKey, m.TaskId)] = m;

            if (keys.Count != memberMap.Count || new HashSet<string>(keys, StringComparer.Ordinal).Count != keys.Count)
                throw HostRpcException.TaskGroupError("task-group.stale-order");

            for (int i = 0; i < keys.Count; i++)
            {
                if (!memberMap.TryGetValue(keys[i], out var m))
                    throw HostRpcException.TaskGroupError("task-group.stale-order");

                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE task_group_members
                    SET sort_order=$ord, updated_at=$now
                    WHERE workspace_key=$wk AND task_id=$tid;
                    """;
                upd.Parameters.AddWithValue("$ord", i);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$wk", m.WorkspaceKey);
                upd.Parameters.AddWithValue("$tid", m.TaskId);
                upd.ExecuteNonQuery();
                MarkUserOrganized(conn, tx, m.WorkspaceKey, m.TaskId);
            }
        }
        else
        {
            var currentRoot = ReadRootOrder(conn, tx);
            var existingMap = new Dictionary<string, OrderRow>(StringComparer.Ordinal);
            foreach (var o in currentRoot)
                existingMap[o.NodeKey] = o;

            if (keys.Count != existingMap.Count || new HashSet<string>(keys, StringComparer.Ordinal).Count != keys.Count)
                throw HostRpcException.TaskGroupError("task-group.stale-order");

            var reordered = new List<OrderRow>(keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                if (!existingMap.TryGetValue(keys[i], out var item))
                    throw HostRpcException.TaskGroupError("task-group.stale-order");
                reordered.Add(item with { SortOrder = i });
                if (item.NodeType == "task" && TryParseTaskNodeKey(item.NodeKey, out var wk, out var tid))
                    MarkUserOrganized(conn, tx, wk, tid);
            }

            WriteRootOrder(conn, tx, reordered, now);
        }

        tx.Commit();
        return "{}"u8.ToArray();
    }

    public byte[] Admit(JsonElement? req)
    {
        if (req is not { ValueKind: JsonValueKind.Object } obj)
            return "{}"u8.ToArray();

        if (!obj.TryGetProperty("tasks", out var tasksElem) || tasksElem.ValueKind != JsonValueKind.Array)
            return "{}"u8.ToArray();

        var items = new List<(JsonElement Elem, long CreatedAt)>();
        foreach (var t in tasksElem.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Object) continue;
            long createdAt = HostDatabase.GetInt64(t, "createdAt") ?? 0;
            items.Add((t, createdAt));
        }
        items.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));

        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        var now = HostDatabase.NowMs();

        foreach (var (t, _) in items)
        {
            var taskId = HostDatabase.GetTrimmedString(t, "taskId");
            if (taskId is null) continue;
            var workspacePath = HostDatabase.GetTrimmedString(t, "workspacePath") ?? string.Empty;
            var workspaceIdentity = HostDatabase.GetTrimmedString(t, "workspaceIdentity");
            var workspaceKey = workspaceIdentity ?? workspacePath;
            var nodeKey = FormatTaskNodeKey(workspaceKey, taskId);

            bool deleted = HostDatabase.GetBool(t, "deleted") ?? false;
            if (deleted)
            {
                using (var dm = conn.CreateCommand())
                {
                    dm.Transaction = tx;
                    dm.CommandText = "DELETE FROM task_group_members WHERE workspace_key=$wk AND task_id=$tid;";
                    dm.Parameters.AddWithValue("$wk", workspaceKey);
                    dm.Parameters.AddWithValue("$tid", taskId);
                    dm.ExecuteNonQuery();
                }
                using (var doCmd = conn.CreateCommand())
                {
                    doCmd.Transaction = tx;
                    doCmd.CommandText = "DELETE FROM task_group_view_node_orders WHERE node_type='task' AND node_key=$nk;";
                    doCmd.Parameters.AddWithValue("$nk", nodeKey);
                    doCmd.ExecuteNonQuery();
                }
                MarkUserOrganized(conn, tx, workspaceKey, taskId);
                continue;
            }

            // Check existing admission
            bool hadAdmission = false;
            string? priorSystemKind = null;
            bool userOrganized = false;
            using (var q = conn.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "SELECT system_kind, user_organized FROM task_group_admissions WHERE workspace_key=$wk AND task_id=$tid;";
                q.Parameters.AddWithValue("$wk", workspaceKey);
                q.Parameters.AddWithValue("$tid", taskId);
                using var r = q.ExecuteReader();
                if (r.Read())
                {
                    hadAdmission = true;
                    priorSystemKind = r.IsDBNull(0) ? null : r.GetString(0);
                    userOrganized = r.GetInt64(1) != 0;
                }
            }

            if (!hadAdmission)
            {
                bool legacy = IsInMembersOrRoot(conn, tx, workspaceKey, taskId, nodeKey);
                userOrganized = legacy;
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT OR IGNORE INTO task_group_admissions(workspace_key, task_id, system_kind, user_organized, creation_id)
                    VALUES($wk, $tid, NULL, $org, NULL);
                    """;
                ins.Parameters.AddWithValue("$wk", workspaceKey);
                ins.Parameters.AddWithValue("$tid", taskId);
                ins.Parameters.AddWithValue("$org", legacy ? 1 : 0);
                ins.ExecuteNonQuery();

                if (!legacy)
                {
                    long minOrder;
                    using (var mc = conn.CreateCommand())
                    {
                        mc.Transaction = tx;
                        mc.CommandText = "SELECT COALESCE(MIN(sort_order), 0) - 1 FROM task_group_view_node_orders;";
                        minOrder = Convert.ToInt64(mc.ExecuteScalar(), CultureInfo.InvariantCulture);
                    }
                    using var io = conn.CreateCommand();
                    io.Transaction = tx;
                    io.CommandText = """
                        INSERT OR IGNORE INTO task_group_view_node_orders(node_type, node_key, sort_order, created_at, updated_at)
                        VALUES('task', $nk, $ord, $now, $now);
                        """;
                    io.Parameters.AddWithValue("$nk", nodeKey);
                    io.Parameters.AddWithValue("$ord", minOrder);
                    io.Parameters.AddWithValue("$now", now);
                    io.ExecuteNonQuery();
                }
            }

            // Auto-grouping for cron / off-peak tasks
            string? sysKind = null;
            string? sysGroupId = null;
            string? sysGroupTitle = null;
            string? sysGroupColor = null;
            if (HostDatabase.GetTrimmedString(t, "cronAutomationId") is not null)
            {
                sysKind = "cron";
                sysGroupId = CronGroupId;
                sysGroupTitle = "cron";
                sysGroupColor = "blue";
            }
            else if (HostDatabase.GetTrimmedString(t, "offPeakTaskId") is not null)
            {
                sysKind = "off-peak";
                sysGroupId = OffPeakGroupId;
                sysGroupTitle = "off-peak";
                sysGroupColor = "purple";
            }

            bool archived = HostDatabase.GetBool(t, "archived") ?? false;
            if (sysKind is not null && priorSystemKind is null)
            {
                using var up = conn.CreateCommand();
                up.Transaction = tx;
                up.CommandText = "UPDATE task_group_admissions SET system_kind=$sk WHERE workspace_key=$wk AND task_id=$tid;";
                up.Parameters.AddWithValue("$sk", sysKind);
                up.Parameters.AddWithValue("$wk", workspaceKey);
                up.Parameters.AddWithValue("$tid", taskId);
                up.ExecuteNonQuery();

                if (!userOrganized && !archived && GetTaskParentGroup(conn, tx, workspaceKey, taskId) is null)
                {
                    EnsureSystemGroup(conn, tx, sysGroupId!, sysGroupTitle!, sysGroupColor!, now);
                    InsertMemberAtTop(conn, tx, sysGroupId!, workspaceKey, workspacePath, workspaceIdentity, taskId, now);
                }
            }
        }

        tx.Commit();
        return "{}"u8.ToArray();
    }

    // ── Internals ───────────────────────────────────────────────────────────────────────────────

    private static void UngroupInternal(SqliteConnection conn, SqliteTransaction tx, string groupId, long now)
    {
        if (ReadGroup(conn, tx, groupId) is null)
            return;

        var members = ReadGroupMembers(conn, tx, groupId);
        var rootOrder = ReadRootOrder(conn, tx);

        int idx = rootOrder.FindIndex(o => o.NodeType == "group" && o.NodeKey == groupId);
        if (idx >= 0)
            rootOrder.RemoveAt(idx);
        else
            idx = rootOrder.Count;

        foreach (var m in members)
        {
            var nk = FormatTaskNodeKey(m.WorkspaceKey, m.TaskId);
            rootOrder.Insert(idx++, new OrderRow("task", nk, 0));
            MarkUserOrganized(conn, tx, m.WorkspaceKey, m.TaskId);
        }

        using (var dm = conn.CreateCommand())
        {
            dm.Transaction = tx;
            dm.CommandText = "DELETE FROM task_group_members WHERE group_id=$gid;";
            dm.Parameters.AddWithValue("$gid", groupId);
            dm.ExecuteNonQuery();
        }
        using (var dg = conn.CreateCommand())
        {
            dg.Transaction = tx;
            dg.CommandText = "DELETE FROM task_groups WHERE group_id=$gid;";
            dg.Parameters.AddWithValue("$gid", groupId);
            dg.ExecuteNonQuery();
        }
        using (var doCmd = conn.CreateCommand())
        {
            doCmd.Transaction = tx;
            doCmd.CommandText = "DELETE FROM task_group_view_node_orders WHERE node_type='group' AND node_key=$gid;";
            doCmd.Parameters.AddWithValue("$gid", groupId);
            doCmd.ExecuteNonQuery();
        }

        WriteRootOrder(conn, tx, rootOrder, now);
    }

    private static void MoveInside(SqliteConnection conn, SqliteTransaction tx, JsonElement input, bool manual, long now)
    {
        if (!input.TryGetProperty("node", out var nodeElem) || nodeElem.ValueKind != JsonValueKind.Object)
            throw HostRpcException.TaskGroupError("task-group.invalid-node");

        var nodeType = HostDatabase.GetTrimmedString(nodeElem, "type");
        string? sourceGroupId = ExtractGroupId(input, "sourceGroupId");
        string? targetGroupId = ExtractGroupId(input, "groupId");

        if (nodeType == "group")
        {
            var gid = HostDatabase.GetTrimmedString(nodeElem, "groupId");
            if (gid is null || ReadGroup(conn, tx, gid) is null)
                throw HostRpcException.TaskGroupError("task-group.not-found");
            if (targetGroupId is not null)
                throw HostRpcException.TaskGroupError("task-group.invalid-group");
            if (sourceGroupId is not null)
                throw HostRpcException.TaskGroupError("task-group.stale-source");

            var rootOrder = ReadRootOrder(conn, tx);
            rootOrder.RemoveAll(o => o.NodeType == "group" && o.NodeKey == gid);
            int insertAt = ResolveAnchorIndex(rootOrder, input);
            rootOrder.Insert(insertAt, new OrderRow("group", gid, 0));
            WriteRootOrder(conn, tx, rootOrder, now);
            return;
        }

        if (nodeType != "task" || !nodeElem.TryGetProperty("task", out var taskElem) || taskElem.ValueKind != JsonValueKind.Object)
            throw HostRpcException.TaskGroupError("task-group.invalid-node");

        var taskId = HostDatabase.GetTrimmedString(taskElem, "taskId")
            ?? throw HostRpcException.TaskGroupError("task-group.invalid-node");
        var wp = HostDatabase.GetTrimmedString(taskElem, "workspacePath") ?? string.Empty;
        var wi = HostDatabase.GetTrimmedString(taskElem, "workspaceIdentity");
        var wk = wi ?? wp;
        var nodeKey = FormatTaskNodeKey(wk, taskId);

        var currentParent = GetTaskParentGroup(conn, tx, wk, taskId);
        if (!string.Equals(currentParent, sourceGroupId, StringComparison.Ordinal))
            throw HostRpcException.TaskGroupError("task-group.stale-source");

        if (targetGroupId is not null && ReadGroup(conn, tx, targetGroupId) is null)
            throw HostRpcException.TaskGroupError($"task-group.not-found: {targetGroupId}");

        if (manual)
            MarkUserOrganized(conn, tx, wk, taskId);

        // Remove old membership and old root order entry
        using (var dm = conn.CreateCommand())
        {
            dm.Transaction = tx;
            dm.CommandText = "DELETE FROM task_group_members WHERE workspace_key=$wk AND task_id=$tid;";
            dm.Parameters.AddWithValue("$wk", wk);
            dm.Parameters.AddWithValue("$tid", taskId);
            dm.ExecuteNonQuery();
        }
        using (var dr = conn.CreateCommand())
        {
            dr.Transaction = tx;
            dr.CommandText = "DELETE FROM task_group_view_node_orders WHERE node_type='task' AND node_key=$nk;";
            dr.Parameters.AddWithValue("$nk", nodeKey);
            dr.ExecuteNonQuery();
        }

        if (targetGroupId is not null)
        {
            var siblings = ReadGroupMembers(conn, tx, targetGroupId)
                .Select(m => new OrderRow("task", FormatTaskNodeKey(m.WorkspaceKey, m.TaskId), m.SortOrder ?? 0))
                .ToList();
            int insertAt = ResolveAnchorIndex(siblings, input);

            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO task_group_members(group_id, workspace_key, workspace_path, workspace_identity, task_id, sort_order, added_at, created_at, updated_at)
                    VALUES($gid, $wk, $wp, $wi, $tid, $ord, $now, $now, $now);
                    """;
                ins.Parameters.AddWithValue("$gid", targetGroupId);
                ins.Parameters.AddWithValue("$wk", wk);
                ins.Parameters.AddWithValue("$wp", wp);
                ins.Parameters.AddWithValue("$wi", (object?)wi ?? DBNull.Value);
                ins.Parameters.AddWithValue("$tid", taskId);
                ins.Parameters.AddWithValue("$ord", insertAt);
                ins.Parameters.AddWithValue("$now", now);
                ins.ExecuteNonQuery();
            }

            siblings.Insert(insertAt, new OrderRow("task", nodeKey, 0));
            for (int i = 0; i < siblings.Count; i++)
            {
                if (!TryParseTaskNodeKey(siblings[i].NodeKey, out var swk, out var stid)) continue;
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE task_group_members SET sort_order=$ord, updated_at=$now WHERE workspace_key=$wk AND task_id=$tid;";
                upd.Parameters.AddWithValue("$ord", i);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$wk", swk);
                upd.Parameters.AddWithValue("$tid", stid);
                upd.ExecuteNonQuery();
            }
        }
        else
        {
            var rootOrder = ReadRootOrder(conn, tx);
            int insertAt = ResolveAnchorIndex(rootOrder, input);
            rootOrder.Insert(insertAt, new OrderRow("task", nodeKey, 0));
            WriteRootOrder(conn, tx, rootOrder, now);
        }
    }

    private static int ResolveAnchorIndex(List<OrderRow> siblings, JsonElement input)
    {
        if (!input.TryGetProperty("anchor", out var anchor) || anchor.ValueKind != JsonValueKind.Object)
            return 0;
        if (!anchor.TryGetProperty("node", out var anchorNode) || anchorNode.ValueKind != JsonValueKind.Object)
            throw HostRpcException.TaskGroupError("task-group.stale-anchor");

        var aType = HostDatabase.GetTrimmedString(anchorNode, "type");
        string? aKey = null;
        if (aType == "group")
        {
            aKey = HostDatabase.GetTrimmedString(anchorNode, "groupId");
        }
        else if (aType == "task" && anchorNode.TryGetProperty("task", out var t) && t.ValueKind == JsonValueKind.Object)
        {
            var tid = HostDatabase.GetTrimmedString(t, "taskId");
            var wk = HostDatabase.GetTrimmedString(t, "workspaceIdentity") ?? HostDatabase.GetTrimmedString(t, "workspacePath") ?? string.Empty;
            if (tid is not null) aKey = FormatTaskNodeKey(wk, tid);
        }

        if (aKey is null)
            throw HostRpcException.TaskGroupError("task-group.stale-anchor");

        int idx = siblings.FindIndex(s => s.NodeType == aType && s.NodeKey == aKey);
        if (idx < 0)
            throw HostRpcException.TaskGroupError("task-group.stale-anchor");

        var side = HostDatabase.GetTrimmedString(anchor, "side");
        return string.Equals(side, "after", StringComparison.OrdinalIgnoreCase) ? idx + 1 : idx;
    }

    private static void EnsureSystemGroup(SqliteConnection conn, SqliteTransaction tx, string id, string title, string color, long now)
    {
        if (ReadGroup(conn, tx, id) is not null) return;
        using (var ins = conn.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT OR IGNORE INTO task_groups(group_id, title, color, created_at, updated_at) VALUES($id,$t,$c,$now,$now);";
            ins.Parameters.AddWithValue("$id", id);
            ins.Parameters.AddWithValue("$t", title);
            ins.Parameters.AddWithValue("$c", color);
            ins.Parameters.AddWithValue("$now", now);
            ins.ExecuteNonQuery();
        }
        var order = ReadRootOrder(conn, tx);
        order.Insert(0, new OrderRow("group", id, 0));
        WriteRootOrder(conn, tx, order, now);
    }

    private static void InsertMemberAtTop(
        SqliteConnection conn, SqliteTransaction tx, string groupId,
        string wk, string wp, string? wi, string taskId, long now)
    {
        var nk = FormatTaskNodeKey(wk, taskId);
        using (var dr = conn.CreateCommand())
        {
            dr.Transaction = tx;
            dr.CommandText = "DELETE FROM task_group_view_node_orders WHERE node_type='task' AND node_key=$nk;";
            dr.Parameters.AddWithValue("$nk", nk);
            dr.ExecuteNonQuery();
        }
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT OR REPLACE INTO task_group_members(group_id, workspace_key, workspace_path, workspace_identity, task_id, sort_order, added_at, created_at, updated_at)
            VALUES($gid, $wk, $wp, $wi, $tid, 0, $now, $now, $now);
            """;
        ins.Parameters.AddWithValue("$gid", groupId);
        ins.Parameters.AddWithValue("$wk", wk);
        ins.Parameters.AddWithValue("$wp", wp);
        ins.Parameters.AddWithValue("$wi", (object?)wi ?? DBNull.Value);
        ins.Parameters.AddWithValue("$tid", taskId);
        ins.Parameters.AddWithValue("$now", now);
        ins.ExecuteNonQuery();
    }

    private static string? GetTaskParentGroup(SqliteConnection conn, SqliteTransaction tx, string wk, string taskId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT group_id FROM task_group_members WHERE workspace_key=$wk AND task_id=$tid LIMIT 1;";
        cmd.Parameters.AddWithValue("$wk", wk);
        cmd.Parameters.AddWithValue("$tid", taskId);
        return cmd.ExecuteScalar() as string;
    }

    private static bool IsInMembersOrRoot(SqliteConnection conn, SqliteTransaction tx, string wk, string taskId, string nodeKey)
    {
        if (GetTaskParentGroup(conn, tx, wk, taskId) is not null) return true;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM task_group_view_node_orders WHERE node_type='task' AND node_key=$nk LIMIT 1;";
        cmd.Parameters.AddWithValue("$nk", nodeKey);
        return cmd.ExecuteScalar() is not null;
    }

    private static void MarkUserOrganized(SqliteConnection conn, SqliteTransaction tx, string wk, string taskId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO task_group_admissions(workspace_key, task_id, system_kind, user_organized, creation_id)
            VALUES($wk, $tid, NULL, 1, NULL)
            ON CONFLICT(workspace_key, task_id) DO UPDATE SET user_organized=1;
            """;
        cmd.Parameters.AddWithValue("$wk", wk);
        cmd.Parameters.AddWithValue("$tid", taskId);
        cmd.ExecuteNonQuery();
    }

    private static List<GroupRow> ReadGroups(SqliteConnection conn)
    {
        var list = new List<GroupRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT group_id, title, color, created_at, updated_at FROM task_groups ORDER BY created_at, group_id;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new GroupRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4)));
        return list;
    }

    private static GroupRow? ReadGroup(SqliteConnection conn, SqliteTransaction tx, string id)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT group_id, title, color, created_at, updated_at FROM task_groups WHERE group_id=$id;";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new GroupRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4)) : null;
    }

    private static List<MemberRow> ReadMembers(SqliteConnection conn)
    {
        var list = new List<MemberRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT group_id, workspace_key, task_id, sort_order
            FROM task_group_members
            ORDER BY coalesce(sort_order, -added_at), workspace_key, task_id;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new MemberRow(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetInt64(3)));
        return list;
    }

    private static List<MemberRow> ReadGroupMembers(SqliteConnection conn, SqliteTransaction tx, string groupId)
    {
        var list = new List<MemberRow>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT group_id, workspace_key, task_id, sort_order
            FROM task_group_members
            WHERE group_id=$gid
            ORDER BY coalesce(sort_order, -added_at), workspace_key, task_id;
            """;
        cmd.Parameters.AddWithValue("$gid", groupId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new MemberRow(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetInt64(3)));
        return list;
    }

    private static List<OrderRow> ReadRootOrder(SqliteConnection conn, SqliteTransaction? tx = null)
    {
        var list = new List<OrderRow>();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT node_type, node_key, sort_order
            FROM task_group_view_node_orders
            ORDER BY sort_order, node_type, node_key;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new OrderRow(r.GetString(0), r.GetString(1), r.GetInt64(2)));
        return list;
    }

    private static void WriteRootOrder(SqliteConnection conn, SqliteTransaction tx, List<OrderRow> order, long now)
    {
        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM task_group_view_node_orders;";
            del.ExecuteNonQuery();
        }

        for (int i = 0; i < order.Count; i++)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT OR REPLACE INTO task_group_view_node_orders(node_type, node_key, sort_order, created_at, updated_at)
                VALUES($t, $k, $ord, $now, $now);
                """;
            ins.Parameters.AddWithValue("$t", order[i].NodeType);
            ins.Parameters.AddWithValue("$k", order[i].NodeKey);
            ins.Parameters.AddWithValue("$ord", i);
            ins.Parameters.AddWithValue("$now", now);
            ins.ExecuteNonQuery();
        }
    }

    private static void WriteGroup(Utf8JsonWriter w, GroupRow g)
    {
        w.WriteStartObject();
        w.WriteString("id", g.Id);
        w.WriteString("title", g.Title);
        w.WriteString("color", g.Color);
        w.WriteNumber("createdAt", g.CreatedAt);
        w.WriteNumber("updatedAt", g.UpdatedAt);
        w.WriteEndObject();
    }

    public static string FormatTaskNodeKey(string workspaceKey, string taskId)
    {
        var buf = new ArrayBufferWriter<byte>(workspaceKey.Length + taskId.Length + 16);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartArray();
            w.WriteStringValue(workspaceKey);
            w.WriteStringValue(taskId);
            w.WriteEndArray();
        }
        return System.Text.Encoding.UTF8.GetString(buf.WrittenSpan);
    }

    private static bool TryParseTaskNodeKey(string nodeKey, out string workspaceKey, out string taskId)
    {
        workspaceKey = string.Empty;
        taskId = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(nodeKey);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != 2)
                return false;
            workspaceKey = doc.RootElement[0].GetString() ?? string.Empty;
            taskId = doc.RootElement[1].GetString() ?? string.Empty;
            return taskId.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? ExtractGroupId(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var val)) return null;
        if (val.ValueKind == JsonValueKind.String)
        {
            var s = val.GetString()?.Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }
        if (val.ValueKind == JsonValueKind.Object)
            return HostDatabase.GetTrimmedString(val, "groupId");
        return null;
    }

    private static List<string> ExtractOrderKeys(JsonElement obj)
    {
        var result = new List<string>();
        JsonElement arr;
        if (obj.TryGetProperty("keys", out var k) && k.ValueKind == JsonValueKind.Array)
            arr = k;
        else if (obj.TryGetProperty("nodeKeys", out var nk) && nk.ValueKind == JsonValueKind.Array)
            arr = nk;
        else
            return result;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrEmpty(s)) result.Add(s);
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                var s = HostDatabase.GetTrimmedString(item, "key");
                if (s is not null) result.Add(s);
            }
        }
        return result;
    }
}
