//! Task groups (sidebar organization) persisted in the shared `tasks-index.sqlite`.
//!
//! Port of the official `TaskGroupRepository` (renderer `services/src/task-groups/repository.ts`):
//! groups, memberships and root-node ordering are stored in `task_groups`,
//! `task_group_members`, `task_group_view_node_orders` and `task_group_admissions`.
//! Task facts themselves stay in the `tasks` table; this module never rewrites them.

use crate::hostdb;
use rusqlite::{params, Connection, OptionalExtension};
use serde_json::{json, Value as J};
use std::path::Path;
use std::time::{SystemTime, UNIX_EPOCH};

const CRON_GROUP_ID: &str = "zcode-default-group-cron";
const OFF_PEAK_GROUP_ID: &str = "zcode-default-group-off-peak";

fn now_ms() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_millis() as i64)
        .unwrap_or(0)
}

fn new_group_id() -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_nanos())
        .unwrap_or(0);
    format!("tg-{nanos:x}")
}

#[derive(Clone)]
struct GroupRow {
    id: String,
    title: String,
    color: String,
    created_at: i64,
    updated_at: i64,
}

#[derive(Clone)]
struct MemberRow {
    group_id: String,
    workspace_key: String,
    task_id: String,
    sort_order: i64,
}

#[derive(Clone)]
struct OrderRow {
    node_type: String,
    node_key: String,
}

struct Structure {
    groups: Vec<GroupRow>,
    members: Vec<MemberRow>,
    order: Vec<OrderRow>,
}

#[derive(Clone, Debug, PartialEq)]
enum Node {
    Group(String),
    Task {
        workspace_key: String,
        task_id: String,
    },
}

impl Node {
    fn key(&self) -> String {
        match self {
            Node::Group(id) => id.clone(),
            Node::Task {
                workspace_key,
                task_id,
            } => task_key(workspace_key, task_id),
        }
    }

    fn key_parts(&self) -> (String, String) {
        match self {
            Node::Group(id) => ("group".to_string(), id.clone()),
            Node::Task { .. } => ("task".to_string(), self.key()),
        }
    }
}

fn task_key(workspace_key: &str, task_id: &str) -> String {
    serde_json::to_string(&json!([workspace_key, task_id]))
        .unwrap_or_else(|_| format!("[{workspace_key:?},{task_id:?}]"))
}

fn read_structure(conn: &Connection) -> Result<Structure, String> {
    let groups = conn
        .prepare(
            "SELECT group_id,title,coalesce(color,'gray'),created_at,updated_at
             FROM task_groups ORDER BY created_at,group_id",
        )
        .and_then(|mut stmt| {
            stmt.query_map([], |row| {
                Ok(GroupRow {
                    id: row.get(0)?,
                    title: row.get(1)?,
                    color: row.get(2)?,
                    created_at: row.get(3)?,
                    updated_at: row.get(4)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()
        })
        .map_err(|error| error.to_string())?;
    let members = conn
        .prepare(
            "SELECT group_id,workspace_key,task_id,coalesce(sort_order,-added_at)
             FROM task_group_members ORDER BY sort_order,workspace_key,task_id",
        )
        .and_then(|mut stmt| {
            stmt.query_map([], |row| {
                Ok(MemberRow {
                    group_id: row.get(0)?,
                    workspace_key: row.get(1)?,
                    task_id: row.get(2)?,
                    sort_order: row.get(3)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()
        })
        .map_err(|error| error.to_string())?;
    let order = conn
        .prepare(
            "SELECT node_type,node_key FROM task_group_view_node_orders
             ORDER BY sort_order,node_type,node_key",
        )
        .and_then(|mut stmt| {
            stmt.query_map([], |row| {
                Ok(OrderRow {
                    node_type: row.get(0)?,
                    node_key: row.get(1)?,
                })
            })?
            .collect::<Result<Vec<_>, _>>()
        })
        .map_err(|error| error.to_string())?;
    Ok(Structure {
        groups,
        members,
        order,
    })
}

fn structure_json(structure: &Structure) -> J {
    json!({
        "groups": structure
            .groups
            .iter()
            .map(|group| json!({
                "id": group.id,
                "title": group.title,
                "color": group.color,
                "createdAt": group.created_at,
                "updatedAt": group.updated_at,
            }))
            .collect::<Vec<_>>(),
        "members": structure
            .members
            .iter()
            .map(|member| json!({
                "groupId": member.group_id,
                "workspaceKey": member.workspace_key,
                "taskId": member.task_id,
                "sortOrder": member.sort_order,
            }))
            .collect::<Vec<_>>(),
        "order": children(structure, None)
            .iter()
            .enumerate()
            .map(|(index, node)| {
                let (node_type, key) = node.key_parts();
                json!({
                    "type": node_type,
                    "key": key,
                    "sortOrder": index as i64,
                })
            })
            .collect::<Vec<_>>(),
    })
}

fn has_group(conn: &Connection, id: &str) -> Result<bool, String> {
    conn.query_row(
        "SELECT 1 FROM task_groups WHERE group_id=?",
        params![id],
        |_| Ok(()),
    )
    .optional()
    .map(|row| row.is_some())
    .map_err(|error| error.to_string())
}

fn parent_of(structure: &Structure, workspace_key: &str, task_id: &str) -> Option<String> {
    structure
        .members
        .iter()
        .find(|member| member.workspace_key == workspace_key && member.task_id == task_id)
        .map(|member| member.group_id.clone())
}

fn children(structure: &Structure, group_id: Option<&str>) -> Vec<Node> {
    if let Some(group_id) = group_id {
        return structure
            .members
            .iter()
            .filter(|member| member.group_id == group_id)
            .map(|member| Node::Task {
                workspace_key: member.workspace_key.clone(),
                task_id: member.task_id.clone(),
            })
            .collect();
    }
    let member_keys: std::collections::HashSet<String> = structure
        .members
        .iter()
        .map(|member| task_key(&member.workspace_key, &member.task_id))
        .collect();
    let group_ids: std::collections::HashSet<&str> = structure
        .groups
        .iter()
        .map(|group| group.id.as_str())
        .collect();
    let mut nodes: Vec<Node> = structure
        .order
        .iter()
        .filter(|node| {
            if node.node_type == "group" {
                group_ids.contains(node.node_key.as_str())
            } else {
                !member_keys.contains(&node.node_key)
            }
        })
        .map(|node| {
            if node.node_type == "group" {
                Node::Group(node.node_key.clone())
            } else {
                // Task order keys are `["workspaceKey","taskId"]`; members carry the parts.
                let parts: Vec<String> = serde_json::from_str(&node.node_key).unwrap_or_default();
                Node::Task {
                    workspace_key: parts.first().cloned().unwrap_or_default(),
                    task_id: parts.get(1).cloned().unwrap_or_default(),
                }
            }
        })
        .collect();
    let ordered: std::collections::HashSet<String> = nodes
        .iter()
        .filter(|node| matches!(node, Node::Group(_)))
        .map(Node::key)
        .collect();
    nodes.extend(
        structure
            .groups
            .iter()
            .filter(|group| !ordered.contains(&group.id))
            .map(|group| Node::Group(group.id.clone())),
    );
    nodes
}

fn write_order(conn: &Connection, nodes: &[Node], group_id: Option<&str>) -> Result<(), String> {
    let now = now_ms();
    for (position, node) in nodes.iter().enumerate() {
        let position = position as i64;
        if let Some(group_id) = group_id {
            if let Node::Task {
                workspace_key,
                task_id,
            } = node
            {
                conn.execute(
                    "UPDATE task_group_members SET sort_order=?,updated_at=?
                     WHERE group_id=? AND workspace_key=? AND task_id=?",
                    params![position, now, group_id, workspace_key, task_id],
                )
                .map_err(|error| error.to_string())?;
            }
            continue;
        }
        let (node_type, key) = node.key_parts();
        conn.execute(
            "INSERT INTO task_group_view_node_orders(node_type,node_key,sort_order,created_at,updated_at)
             VALUES(?,?,?,?,?)
             ON CONFLICT(node_type,node_key) DO UPDATE SET
               sort_order=excluded.sort_order, updated_at=excluded.updated_at",
            params![node_type, key, position, now, now],
        )
        .map_err(|error| error.to_string())?;
    }
    Ok(())
}

fn mark_organized(conn: &Connection, workspace_key: &str, task_id: &str) -> Result<(), String> {
    conn.execute(
        "INSERT INTO task_group_admissions(workspace_key,task_id,user_organized) VALUES(?,?,1)
         ON CONFLICT(workspace_key,task_id) DO UPDATE SET user_organized=1",
        params![workspace_key, task_id],
    )
    .map_err(|error| error.to_string())?;
    Ok(())
}

fn read(home: &Path) -> Result<J, String> {
    let conn = hostdb::open(home)?;
    Ok(structure_json(&read_structure(&conn)?))
}

fn save(home: &Path, input: &J) -> Result<J, String> {
    if !input.is_object() {
        return Err("task-group.invalid-input".into());
    }
    let mut conn = hostdb::open(home)?;
    let structure = read_structure(&conn)?;
    let id = input.get("id").and_then(|v| v.as_str());
    let previous = id.and_then(|id| structure.groups.iter().find(|group| group.id == id));
    if id.is_some() && previous.is_none() {
        return Err("task-group.not-found".into());
    }
    let title = input
        .get("title")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|title| !title.is_empty())
        .map(String::from)
        .or_else(|| previous.map(|group| group.title.clone()))
        .unwrap_or_else(|| "New group".to_string());
    if title.is_empty() {
        return Err("task-group.title-required".into());
    }
    let color = input
        .get("color")
        .and_then(|v| v.as_str())
        .map(String::from)
        .or_else(|| previous.map(|group| group.color.clone()))
        .unwrap_or_else(|| "gray".to_string());
    let created_at = previous
        .map(|group| group.created_at)
        .unwrap_or_else(now_ms);
    let updated_at = now_ms();
    let group_id = previous
        .map(|group| group.id.clone())
        .unwrap_or_else(new_group_id);

    let tx = conn.transaction().map_err(|error| error.to_string())?;
    tx.execute(
        "INSERT INTO task_groups(group_id,title,color,created_at,updated_at) VALUES(?,?,?,?,?)
         ON CONFLICT(group_id) DO UPDATE SET
           title=excluded.title,color=excluded.color,updated_at=excluded.updated_at",
        params![group_id, title, color, created_at, updated_at],
    )
    .map_err(|error| error.to_string())?;
    if previous.is_none() {
        let mut root = vec![Node::Group(group_id.clone())];
        root.extend(
            children(&structure, None)
                .into_iter()
                .filter(|node| node.key() != group_id),
        );
        write_order(&tx, &root, None)?;
    }
    tx.commit().map_err(|error| error.to_string())?;
    Ok(json!({
        "id": group_id,
        "title": title,
        "color": color,
        "createdAt": created_at,
        "updatedAt": updated_at,
    }))
}

fn ungroup(home: &Path, group_id: &str) -> Result<J, String> {
    let mut conn = hostdb::open(home)?;
    if !has_group(&conn, group_id)? {
        return Ok(json!({}));
    }
    let structure = read_structure(&conn)?;
    let members = children(&structure, Some(group_id));
    let root: Vec<Node> = children(&structure, None)
        .into_iter()
        .flat_map(|node| {
            if node.key() == group_id {
                members.clone()
            } else {
                vec![node]
            }
        })
        .collect();
    let tx = conn.transaction().map_err(|error| error.to_string())?;
    for member in &members {
        if let Node::Task {
            workspace_key,
            task_id,
        } = member
        {
            mark_organized(&tx, workspace_key, task_id)?;
        }
    }
    tx.execute(
        "DELETE FROM task_group_members WHERE group_id=?",
        params![group_id],
    )
    .map_err(|error| error.to_string())?;
    tx.execute(
        "DELETE FROM task_groups WHERE group_id=?",
        params![group_id],
    )
    .map_err(|error| error.to_string())?;
    tx.execute(
        "DELETE FROM task_group_view_node_orders WHERE node_type='group' AND node_key=?",
        params![group_id],
    )
    .map_err(|error| error.to_string())?;
    write_order(&tx, &root, None)?;
    tx.commit().map_err(|error| error.to_string())?;
    Ok(json!({}))
}

fn parse_node(value: &J) -> Result<Node, String> {
    let node_type = value.get("type").and_then(|v| v.as_str()).unwrap_or("");
    if node_type == "group" {
        return value
            .get("groupId")
            .and_then(|v| v.as_str())
            .map(|id| Node::Group(id.to_string()))
            .ok_or_else(|| "task-group.invalid-group".to_string());
    }
    if node_type != "task" {
        return Err("task-group.invalid-node".into());
    }
    let task = value
        .get("task")
        .ok_or_else(|| "task-group.invalid-node".to_string())?;
    let workspace_path = task
        .get("workspacePath")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let workspace_identity = task
        .get("workspaceIdentity")
        .and_then(|v| v.as_str())
        .map(str::trim)
        .filter(|identity| !identity.is_empty());
    let task_id = task.get("taskId").and_then(|v| v.as_str()).unwrap_or("");
    if task_id.is_empty() {
        return Err("task-group.invalid-node".into());
    }
    Ok(Node::Task {
        workspace_key: workspace_identity.unwrap_or(workspace_path).to_string(),
        task_id: task_id.to_string(),
    })
}

fn optional_group(value: Option<&J>) -> Option<String> {
    value.and_then(|v| match v {
        J::String(id) => Some(id.clone()),
        J::Object(_) => v.get("groupId").and_then(|v| v.as_str()).map(String::from),
        _ => None,
    })
}

fn move_inside(conn: &Connection, input: &J, manual: bool) -> Result<(), String> {
    let node = parse_node(
        input
            .get("node")
            .ok_or_else(|| "task-group.invalid-node".to_string())?,
    )?;
    let source_group_id = optional_group(input.get("sourceGroupId"));
    let target_group_id = optional_group(input.get("groupId"));
    let structure = read_structure(conn)?;

    let current_parent = match &node {
        Node::Task {
            workspace_key,
            task_id,
        } => parent_of(&structure, workspace_key, task_id),
        Node::Group(_) => None,
    };
    if current_parent != source_group_id {
        return Err("task-group.stale-source".into());
    }
    if let Node::Group(id) = &node {
        if target_group_id.is_some() || !has_group(conn, id)? {
            return Err("task-group.invalid-group".into());
        }
    }
    if let Some(target) = &target_group_id {
        if !has_group(conn, target)? {
            return Err("task-group.not-found".into());
        }
    }

    let mut destination: Vec<Node> = children(&structure, target_group_id.as_deref())
        .into_iter()
        .filter(|candidate| candidate != &node)
        .collect();
    let anchor = input.get("anchor").filter(|anchor| !anchor.is_null());
    let index = if let Some(anchor) = anchor {
        let anchor_node = parse_node(
            anchor
                .get("node")
                .ok_or_else(|| "task-group.stale-anchor".to_string())?,
        )?;
        destination
            .iter()
            .position(|candidate| candidate == &anchor_node)
            .ok_or_else(|| "task-group.stale-anchor".to_string())?
    } else {
        0
    };
    let after = anchor
        .and_then(|anchor| anchor.get("side"))
        .and_then(|v| v.as_str())
        == Some("after");
    destination.insert(index + usize::from(after), node.clone());

    if let Node::Task {
        workspace_key,
        task_id,
    } = &node
    {
        if manual {
            mark_organized(conn, workspace_key, task_id)?;
        }
        conn.execute(
            "DELETE FROM task_group_members WHERE workspace_key=? AND task_id=?",
            params![workspace_key, task_id],
        )
        .map_err(|error| error.to_string())?;
        if let Some(group_id) = &target_group_id {
            let now = now_ms();
            let task = input
                .get("node")
                .and_then(|node| node.get("task"))
                .cloned()
                .unwrap_or(J::Null);
            conn.execute(
                "INSERT INTO task_group_members(group_id,workspace_key,workspace_path,
                    workspace_identity,task_id,sort_order,added_at,created_at,updated_at)
                 VALUES(?,?,?,?,?,0,?,?,?)",
                params![
                    group_id,
                    workspace_key,
                    task.get("workspacePath")
                        .and_then(|v| v.as_str())
                        .unwrap_or(""),
                    task.get("workspaceIdentity").and_then(|v| v.as_str()),
                    task_id,
                    now,
                    now,
                    now
                ],
            )
            .map_err(|error| error.to_string())?;
        }
    }
    write_order(conn, &destination, target_group_id.as_deref())?;
    Ok(())
}

fn admit(home: &Path, tasks: &[J], placement: Option<&J>) -> Result<J, String> {
    let conn = hostdb::open(home)?;
    // One transaction for the whole batch: a failed insert must not leave half-admitted tasks
    // and half-updated ordering behind (official repository wraps admit in a transaction).
    let tx = conn
        .unchecked_transaction()
        .map_err(|error| error.to_string())?;
    let mut ordered = tasks.to_vec();
    ordered.sort_by_key(|task| task.get("createdAt").and_then(|v| v.as_i64()).unwrap_or(0));
    let placement_task = placement
        .and_then(|placement| placement.get("task"))
        .cloned();

    for task in &ordered {
        let workspace_path = task
            .get("workspacePath")
            .and_then(|v| v.as_str())
            .unwrap_or("");
        let workspace_identity = task
            .get("workspaceIdentity")
            .and_then(|v| v.as_str())
            .map(str::trim)
            .filter(|identity| !identity.is_empty());
        let workspace_key = workspace_identity.unwrap_or(workspace_path).to_string();
        let task_id = task.get("taskId").and_then(|v| v.as_str()).unwrap_or("");
        if task_id.is_empty() {
            continue;
        }
        let key = task_key(&workspace_key, task_id);
        if task.get("deleted").and_then(|v| v.as_bool()) == Some(true) {
            tx.execute(
                "DELETE FROM task_group_members WHERE workspace_key=? AND task_id=?",
                params![workspace_key, task_id],
            )
            .map_err(|error| error.to_string())?;
            tx.execute(
                "DELETE FROM task_group_view_node_orders WHERE node_type='task' AND node_key=?",
                params![key],
            )
            .map_err(|error| error.to_string())?;
            mark_organized(&tx, &workspace_key, task_id)?;
            continue;
        }

        let admission = tx
            .query_row(
                "SELECT system_kind,user_organized,creation_id
                 FROM task_group_admissions WHERE workspace_key=? AND task_id=?",
                params![workspace_key, task_id],
                |row| {
                    Ok((
                        row.get::<_, Option<String>>(0)?,
                        row.get::<_, i64>(1)? != 0,
                        row.get::<_, Option<String>>(2)?,
                    ))
                },
            )
            .optional()
            .map_err(|error| error.to_string())?;
        let (system_kind, user_organized, creation_id) = match admission {
            Some(admission) => admission,
            None => {
                let legacy = tx
                    .query_row(
                        "SELECT 1 FROM task_group_members WHERE workspace_key=? AND task_id=?
                         UNION ALL
                         SELECT 1 FROM task_group_view_node_orders
                           WHERE node_type='task' AND node_key=? LIMIT 1",
                        params![workspace_key, task_id, key],
                        |_| Ok(()),
                    )
                    .optional()
                    .map_err(|error| error.to_string())?
                    .is_some();
                tx.execute(
                    "INSERT INTO task_group_admissions(workspace_key,task_id,user_organized)
                     VALUES(?,?,?)",
                    params![workspace_key, task_id, i64::from(legacy)],
                )
                .map_err(|error| error.to_string())?;
                if !legacy {
                    let order: i64 = tx
                        .query_row(
                            "SELECT coalesce(min(sort_order),0)-1 FROM task_group_view_node_orders",
                            [],
                            |row| row.get(0),
                        )
                        .unwrap_or(-1);
                    let now = now_ms();
                    tx.execute(
                        "INSERT INTO task_group_view_node_orders(node_type,node_key,
                            sort_order,created_at,updated_at) VALUES('task',?,?,?,?)",
                        params![key, order, now, now],
                    )
                    .map_err(|error| error.to_string())?;
                }
                (None, legacy, None)
            }
        };

        let system_kind_new = if task.get("cronAutomationId").is_some_and(|v| !v.is_null()) {
            Some("cron")
        } else if task.get("offPeakTaskId").is_some_and(|v| !v.is_null()) {
            Some("off-peak")
        } else {
            None
        };
        if let Some(kind) = system_kind_new {
            if system_kind.is_none() {
                tx.execute(
                    "UPDATE task_group_admissions SET system_kind=?
                     WHERE workspace_key=? AND task_id=?",
                    params![kind, workspace_key, task_id],
                )
                .map_err(|error| error.to_string())?;
                let archived = task.get("archived").and_then(|v| v.as_bool()) == Some(true);
                let structure = read_structure(&tx)?;
                let has_parent = parent_of(&structure, &workspace_key, task_id).is_some();
                if !user_organized && !archived && !has_parent {
                    let group_id = if kind == "cron" {
                        CRON_GROUP_ID
                    } else {
                        OFF_PEAK_GROUP_ID
                    };
                    if !has_group(&tx, group_id)? {
                        let now = now_ms();
                        let color = if kind == "cron" { "blue" } else { "purple" };
                        tx.execute(
                            "INSERT INTO task_groups(group_id,title,color,created_at,updated_at)
                             VALUES(?,?,?,?,?)",
                            params![group_id, kind, color, now, now],
                        )
                        .map_err(|error| error.to_string())?;
                        let structure = read_structure(&tx)?;
                        let mut root = vec![Node::Group(group_id.to_string())];
                        root.extend(
                            children(&structure, None)
                                .into_iter()
                                .filter(|node| node.key() != group_id),
                        );
                        write_order(&tx, &root, None)?;
                    }
                    let source = source_group(&tx, &workspace_key, task_id)?;
                    move_inside(
                        &tx,
                        &json!({
                            "node": {"type": "task", "task": task},
                            "sourceGroupId": source,
                            "groupId": group_id,
                        }),
                        false,
                    )?;
                }
            }
        }

        if let Some(placement_task) = &placement_task {
            let placement_key = task_key(
                placement_task
                    .get("workspaceIdentity")
                    .and_then(|v| v.as_str())
                    .map(str::trim)
                    .filter(|identity| !identity.is_empty())
                    .or_else(|| placement_task.get("workspacePath").and_then(|v| v.as_str()))
                    .unwrap_or(""),
                placement_task
                    .get("taskId")
                    .and_then(|v| v.as_str())
                    .unwrap_or(""),
            );
            if placement_key == key && creation_id.is_none() {
                let group = placement
                    .and_then(|placement| placement.get("groupId"))
                    .and_then(|v| v.as_str())
                    .filter(|group| has_group(&tx, group).unwrap_or(false));
                if !user_organized {
                    let source = source_group(&tx, &workspace_key, task_id)?;
                    move_inside(
                        &tx,
                        &json!({
                            "node": {"type": "task", "task": task},
                            "sourceGroupId": source,
                            "groupId": group,
                        }),
                        true,
                    )?;
                }
                let creation_id = placement
                    .and_then(|placement| placement.get("creationId"))
                    .and_then(|v| v.as_str());
                tx.execute(
                    "UPDATE task_group_admissions SET creation_id=?
                     WHERE workspace_key=? AND task_id=?",
                    params![creation_id, workspace_key, task_id],
                )
                .map_err(|error| error.to_string())?;
            }
        }
    }
    tx.commit().map_err(|error| error.to_string())?;
    Ok(json!({}))
}

fn source_group(
    conn: &Connection,
    workspace_key: &str,
    task_id: &str,
) -> Result<Option<String>, String> {
    Ok(parent_of(&read_structure(conn)?, workspace_key, task_id))
}

fn move_group(home: &Path, input: &J) -> Result<J, String> {
    if !input.is_object() {
        return Err("task-group.invalid-input".into());
    }
    let mut conn = hostdb::open(home)?;
    let tx = conn.transaction().map_err(|error| error.to_string())?;
    move_inside(&tx, input, true)?;
    tx.commit().map_err(|error| error.to_string())?;
    Ok(json!({}))
}

/// Reorder one sibling list (root or one group) without moving anything between parents.
///
/// `keys` must be exactly the current children, so a stale client cannot silently drop or
/// duplicate a node. Unknown/duplicated keys are rejected instead of partially applied.
fn reorder_group(home: &Path, input: &J) -> Result<J, String> {
    let group_id = optional_group(input.get("groupId"));
    let keys: Vec<String> = input
        .get("keys")
        .or_else(|| input.get("nodeKeys"))
        .and_then(|value| value.as_array())
        .map(|items| {
            items
                .iter()
                .filter_map(|item| {
                    item.as_str().map(String::from).or_else(|| {
                        item.get("key")
                            .and_then(|value| value.as_str())
                            .map(String::from)
                    })
                })
                .collect()
        })
        .unwrap_or_default();
    if keys.is_empty() {
        return Err("task-group.invalid-order".into());
    }
    let mut conn = hostdb::open(home)?;
    if let Some(group_id) = &group_id {
        if !has_group(&conn, group_id)? {
            return Err("task-group.not-found".into());
        }
    }
    let structure = read_structure(&conn)?;
    let current = children(&structure, group_id.as_deref());
    let mut expected: std::collections::HashSet<String> = current.iter().map(Node::key).collect();
    let mut ordered: Vec<Node> = Vec::with_capacity(keys.len());
    for key in keys {
        if !expected.remove(&key) {
            return Err("task-group.stale-order".into());
        }
        let node = current
            .iter()
            .find(|node| node.key() == key)
            .cloned()
            .ok_or_else(|| "task-group.stale-order".to_string())?;
        ordered.push(node);
    }
    if !expected.is_empty() {
        return Err("task-group.stale-order".into());
    }
    let tx = conn.transaction().map_err(|error| error.to_string())?;
    for node in &ordered {
        if let Node::Task {
            workspace_key,
            task_id,
        } = node
        {
            mark_organized(&tx, workspace_key, task_id)?;
        }
    }
    write_order(&tx, &ordered, group_id.as_deref())?;
    tx.commit().map_err(|error| error.to_string())?;
    Ok(json!({}))
}

/// Delete a group while *releasing* its member tasks back to the root list. Tasks are never
/// deleted by task-group organization; asking for that is an explicit error.
fn delete_group(home: &Path, input: &J) -> Result<J, String> {
    if input.get("deleteTasks").and_then(|value| value.as_bool()) == Some(true) {
        return Err("task-group.tasks-not-deletable".into());
    }
    let group_id = match input {
        J::String(id) => id.clone(),
        other => other
            .get("groupId")
            .or_else(|| other.get("id"))
            .and_then(|value| value.as_str())
            .unwrap_or("")
            .to_string(),
    };
    if group_id.is_empty() {
        return Err("task-group.invalid-group".into());
    }
    ungroup(home, &group_id)?;
    Ok(json!({"deleted": group_id}))
}

/// `dispatch` receives the already-unwrapped RPC params for one `task-groups.*` call.
pub fn dispatch(home: &Path, method: &str, req: &J) -> Result<J, String> {
    match method {
        "read" => read(home),
        "save" => save(home, first_object(req)),
        "reorder" => reorder_group(home, first_object(req)),
        "delete" => delete_group(home, first_object(req)),
        "ungroup" => {
            let id = match req {
                J::String(id) => id.clone(),
                J::Array(args) => args
                    .first()
                    .and_then(|v| v.as_str())
                    .map(String::from)
                    .or_else(|| {
                        args.first()
                            .and_then(|v| v.get("id"))
                            .and_then(|v| v.as_str())
                            .map(String::from)
                    })
                    .unwrap_or_default(),
                J::Object(_) => req
                    .get("id")
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .to_string(),
                _ => String::new(),
            };
            ungroup(home, &id)
        }
        "move" => move_group(home, first_object(req)),
        "admit" => {
            let (tasks, placement) = match req {
                J::Array(args) => {
                    if let Some(list) = args.first().and_then(|v| v.as_array()) {
                        (list.clone(), args.get(1).filter(|v| !v.is_null()))
                    } else if let Some(input) = args.first().filter(|v| v.get("tasks").is_some()) {
                        (
                            input
                                .get("tasks")
                                .and_then(|v| v.as_array())
                                .cloned()
                                .unwrap_or_default(),
                            input.get("placement").filter(|v| !v.is_null()),
                        )
                    } else {
                        (
                            args.iter()
                                .filter(|task| task.get("taskId").is_some())
                                .cloned()
                                .collect(),
                            None,
                        )
                    }
                }
                J::Object(_) => (
                    req.get("tasks")
                        .and_then(|v| v.as_array())
                        .cloned()
                        .unwrap_or_default(),
                    req.get("placement").filter(|v| !v.is_null()),
                ),
                _ => (Vec::new(), None),
            };
            admit(home, &tasks, placement)
        }
        _ => Ok(json!({})),
    }
}

fn first_object(req: &J) -> &J {
    match req {
        J::Array(args) => args.first().unwrap_or(&J::Null),
        other => other,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::PathBuf;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_home(tag: &str) -> PathBuf {
        let home = std::env::temp_dir().join(format!(
            "zcode-taskgroups-{tag}-{}-{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|duration| duration.as_nanos())
                .unwrap_or(0)
        ));
        std::fs::create_dir_all(&home).unwrap();
        home
    }

    fn task(workspace: &str, task_id: &str) -> J {
        json!({"hostId": "local", "workspacePath": workspace, "taskId": task_id})
    }

    #[test]
    fn save_read_move_and_ungroup() {
        let home = temp_home("move");
        let ws = home.join("ws").to_string_lossy().to_string();
        crate::hostdb::open(&home).unwrap();

        let group = super::dispatch(&home, "save", &json!({"title": "Batch"})).unwrap();
        let group_id = group["id"].as_str().unwrap().to_string();
        super::dispatch(&home, "admit", &json!([task(&ws, "t1")])).unwrap();

        let read = super::dispatch(&home, "read", &J::Null).unwrap();
        assert_eq!(read["groups"][0]["title"], "Batch");
        assert_eq!(read["order"].as_array().unwrap().len(), 2);

        super::dispatch(
            &home,
            "move",
            &json!({
                "node": {"type": "task", "task": task(&ws, "t1")},
                "sourceGroupId": J::Null,
                "groupId": group_id,
            }),
        )
        .unwrap();
        let read = super::dispatch(&home, "read", &J::Null).unwrap();
        assert_eq!(read["members"].as_array().unwrap().len(), 1);
        assert_eq!(read["members"][0]["taskId"], "t1");

        super::dispatch(
            &home,
            "move",
            &json!({
                "node": {"type": "task", "task": task(&ws, "t1")},
                "sourceGroupId": group_id,
                "groupId": J::Null,
            }),
        )
        .unwrap();
        let read = super::dispatch(&home, "read", &J::Null).unwrap();
        assert!(read["members"].as_array().unwrap().is_empty());

        super::dispatch(
            &home,
            "move",
            &json!({
                "node": {"type": "task", "task": task(&ws, "t1")},
                "sourceGroupId": J::Null,
                "groupId": group_id,
            }),
        )
        .unwrap();
        super::dispatch(&home, "ungroup", &json!(group_id)).unwrap();
        let read = super::dispatch(&home, "read", &J::Null).unwrap();
        assert!(read["groups"].as_array().unwrap().is_empty());
        assert!(read["members"].as_array().unwrap().is_empty());
        assert!(read["order"]
            .as_array()
            .unwrap()
            .iter()
            .any(|node| node["type"] == "task" && node["key"] == task_key(&ws, "t1")));
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn deleted_task_is_removed_and_tombstoned() {
        let home = temp_home("delete");
        let ws = home.join("ws").to_string_lossy().to_string();
        super::dispatch(&home, "admit", &json!([task(&ws, "t1")])).unwrap();
        super::dispatch(
            &home,
            "admit",
            &json!([{"hostId": "local", "workspacePath": ws, "taskId": "t1", "deleted": true}]),
        )
        .unwrap();
        let read = super::dispatch(&home, "read", &J::Null).unwrap();
        assert!(read["order"].as_array().unwrap().is_empty());
        let conn = crate::hostdb::open(&home).unwrap();
        let organized: i64 = conn
            .query_row(
                "SELECT user_organized FROM task_group_admissions WHERE task_id='t1'",
                [],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(organized, 1);
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn system_tasks_join_default_groups() {
        let home = temp_home("system");
        let ws = home.join("ws").to_string_lossy().to_string();
        super::dispatch(
            &home,
            "admit",
            &json!([{"hostId": "local", "workspacePath": ws, "taskId": "cron1",
                    "cronAutomationId": "auto1"}]),
        )
        .unwrap();
        let read = super::dispatch(&home, "read", &J::Null).unwrap();
        assert!(read["groups"]
            .as_array()
            .unwrap()
            .iter()
            .any(|group| group["id"] == CRON_GROUP_ID));
        assert_eq!(read["members"][0]["taskId"], "cron1");
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn reorder_root_rejects_stale_sets_and_persists() {
        let home = temp_home("reorder");
        let ws = home.join("ws").to_string_lossy().to_string();
        super::dispatch(&home, "admit", &json!([task(&ws, "t1"), task(&ws, "t2")])).unwrap();
        let read = super::dispatch(&home, "read", &J::Null).unwrap();
        let mut keys: Vec<String> = read["order"]
            .as_array()
            .unwrap()
            .iter()
            .map(|node| node["key"].as_str().unwrap().to_string())
            .collect();
        assert_eq!(keys.len(), 2);
        // Stale set: a key that is not a current child must fail without reordering.
        let err = super::dispatch(
            &home,
            "reorder",
            &json!({"keys": [keys[0].clone(), "not-a-child"]}),
        )
        .unwrap_err();
        assert_eq!(err, "task-group.stale-order");

        keys.reverse();
        super::dispatch(&home, "reorder", &json!({"keys": keys})).unwrap();
        let reread = super::dispatch(&home, "read", &J::Null).unwrap();
        let after: Vec<String> = reread["order"]
            .as_array()
            .unwrap()
            .iter()
            .map(|node| node["key"].as_str().unwrap().to_string())
            .collect();
        assert_eq!(after, keys);
        std::fs::remove_dir_all(home).ok();
    }

    #[test]
    fn delete_group_releases_tasks_and_never_deletes_them() {
        let home = temp_home("delete-group");
        let ws = home.join("ws").to_string_lossy().to_string();
        let group = super::dispatch(&home, "save", &json!({"title": "Temp"})).unwrap();
        let group_id = group["id"].as_str().unwrap().to_string();
        super::dispatch(&home, "admit", &json!([task(&ws, "t1")])).unwrap();
        super::dispatch(
            &home,
            "move",
            &json!({
                "node": {"type": "task", "task": task(&ws, "t1")},
                "sourceGroupId": J::Null,
                "groupId": group_id,
            }),
        )
        .unwrap();

        let err = super::dispatch(
            &home,
            "delete",
            &json!({"groupId": group_id, "deleteTasks": true}),
        )
        .unwrap_err();
        assert_eq!(err, "task-group.tasks-not-deletable");

        super::dispatch(&home, "delete", &json!({"groupId": group_id})).unwrap();
        let read = super::dispatch(&home, "read", &J::Null).unwrap();
        assert!(read["groups"].as_array().unwrap().is_empty());
        assert!(read["members"].as_array().unwrap().is_empty());
        assert!(read["order"]
            .as_array()
            .unwrap()
            .iter()
            .any(|node| node["type"] == "task" && node["key"] == task_key(&ws, "t1")));
        std::fs::remove_dir_all(home).ok();
    }
}
