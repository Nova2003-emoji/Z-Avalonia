using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services.Mock;

public sealed partial class MockHostTransport : IHostTransport
{
    private void HandleProjectTree(RpcRequestEnvelope request)
    {
        string projectId = "proj-zcode";
        if (request.Params is { } parameters && parameters.TryGetProperty("projectId", out var id) &&
            id.ValueKind == JsonValueKind.String)
        {
            projectId = id.GetString() ?? projectId;
        }

        var project = _projects.FirstOrDefault(p => p.Id == projectId) ?? _projects[0];
        var root = project.PrimaryRoot;

        var children = _options.Rich
            ? new List<ProjectNodeDto>
            {
                new()
                {
                    Name = "src", Path = Path.Combine(root, "src"), Kind = "folder",
                    Children =
                    [
                        new ProjectNodeDto
                        {
                            Name = "ZCode.App", Path = Path.Combine(root, "src/ZCode.App"), Kind = "folder",
                            Children =
                            [
                                new ProjectNodeDto { Name = "Views", Path = Path.Combine(root, "src/ZCode.App/Views"), Kind = "folder" },
                                new ProjectNodeDto { Name = "Program.cs", Path = Path.Combine(root, "src/ZCode.App/Program.cs"), Kind = "file" },
                            ],
                        },
                        new ProjectNodeDto
                        {
                            Name = "ZCode.Controls", Path = Path.Combine(root, "src/ZCode.Controls"), Kind = "folder",
                            Children =
                            [
                                new ProjectNodeDto { Name = "Themes", Path = Path.Combine(root, "src/ZCode.Controls/Themes"), Kind = "folder" },
                                new ProjectNodeDto { Name = "ArcTranscriptRenderer.cs", Path = Path.Combine(root, "src/ZCode.Controls/ArcTranscriptRenderer.cs"), Kind = "file" },
                            ],
                        },
                    ],
                },
                new ProjectNodeDto
                {
                    Name = "docs", Path = Path.Combine(root, "docs"), Kind = "folder",
                    Children =
                    [
                        new ProjectNodeDto { Name = "m7-ui-notes.md", Path = Path.Combine(root, "docs/m7-ui-notes.md"), Kind = "file" },
                    ],
                },
                new ProjectNodeDto { Name = "README.md", Path = Path.Combine(root, "README.md"), Kind = "file" },
                new ProjectNodeDto { Name = "ZCode.sln", Path = Path.Combine(root, "ZCode.sln"), Kind = "file" },
            }
            : new List<ProjectNodeDto>
            {
                new() { Name = "src", Path = Path.Combine(root, "src"), Kind = "folder" },
                new() { Name = "docs", Path = Path.Combine(root, "docs"), Kind = "folder" },
                new() { Name = "README.md", Path = Path.Combine(root, "README.md"), Kind = "file" },
            };

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProjectTreeResult
        {
            ProjectId = project.Id,
            Roots =
            [
                new ProjectNodeDto
                {
                    Name = project.Name,
                    Path = root,
                    Kind = "folder",
                    Children = children.ToArray(),
                },
            ],
        }));
    }

    private void HandleTaskList(RpcRequestEnvelope request)
    {
        int offset = 0;
        int limit = 50;
        string? projectId = null;

        if (request.Params is { } parameters)
        {
            if (parameters.TryGetProperty("cursor", out var cursor) && cursor.ValueKind == JsonValueKind.String)
            {
                int.TryParse(cursor.GetString(), out offset);
            }

            if (parameters.TryGetProperty("limit", out var limitElement) && limitElement.TryGetInt32(out var parsedLimit))
            {
                limit = Math.Clamp(parsedLimit, 1, 200);
            }

            if (parameters.TryGetProperty("projectId", out var projectElement) && projectElement.ValueKind == JsonValueKind.String)
            {
                projectId = projectElement.GetString();
            }
        }

        var filtered = string.IsNullOrEmpty(projectId)
            ? _tasks
            : _tasks.Where(t => t.ProjectId == projectId).ToList();

        var page = filtered.Skip(offset).Take(limit).ToArray();
        var next = offset + page.Length < filtered.Count ? (offset + page.Length).ToString() : null;

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new TaskListResult
        {
            Items = page,
            NextCursor = next,
            Revision = 7,
        }));
    }

    private ProjectDto WithIcon(ProjectDto project) =>
        _projectIcons.TryGetValue(project.Id, out var icon)
            ? project with { Icon = icon }
            : project;

    private void HandleProjectSetIcon(RpcRequestEnvelope request)
    {
        var projectId = ReadString(request, "projectId") ?? string.Empty;
        var icon = ReadString(request, "icon");
        if (projectId.Length == 0)
        {
            EnqueueError(request.Id, RpcErrorCodes.InvalidParams, "projectId is required", null);
            return;
        }
        if (!string.IsNullOrEmpty(icon) &&
            (icon.Length > 8 || icon.Any(ch => char.IsControl(ch) || ch is '<' or '>' or '&' or '/' or '\\')))
        {
            EnqueueError(request.Id, RpcErrorCodes.InvalidParams, "project.icon-invalid", null);
            return;
        }

        lock (_stateGate)
        {
            if (string.IsNullOrEmpty(icon)) _projectIcons.Remove(projectId);
            else _projectIcons[projectId] = icon;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProjectSetIconResult
        {
            ProjectId = projectId,
            Icon = icon,
        }));
    }

    private void HandleRichFsList(RpcRequestEnvelope request)
    {
        var root = _projects[0].PrimaryRoot;
        var relative = ReadString(request, "path") ?? string.Empty;
        var current = string.IsNullOrEmpty(relative) ? root : Path.Combine(root, relative);
        var prefix = string.IsNullOrEmpty(relative) ? string.Empty : relative.Replace('\\', '/') + "/";

        FsEntryDto Entry(string name, string kind, long size = 0) => new()
        {
            Name = name,
            Path = Path.Combine(current, name),
            RelativePath = prefix + name,
            Kind = kind,
            Size = size,
            MtimeMs = DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeMilliseconds(),
        };

        var top = string.IsNullOrEmpty(relative);
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new FsListResult
        {
            Path = current,
            RelativePath = relative,
            Entries = top
                ?
                [
                    Entry("src", "directory"),
                    Entry("docs", "directory"),
                    Entry("assets", "directory"),
                    Entry("README.md", "file", 4_812),
                    Entry("ZCode.sln", "file", 2_120),
                    Entry("Directory.Build.props", "file", 1_940),
                ]
                :
                [
                    Entry("ZCode.App", "directory"),
                    Entry("ZCode.Controls", "directory"),
                    Entry("ZCode.ViewModels", "directory"),
                    Entry("ThemeTokens.axaml", "file", 6_240),
                ],
        }));
    }

    private void HandleRichFsRead(RpcRequestEnvelope request)
    {
        var path = ReadString(request, "path") ?? "README.md";
        var content = path.EndsWith("ThemeTokens.axaml", StringComparison.OrdinalIgnoreCase)
            ? """
              <ResourceDictionary.ThemeDictionaries>
                <ResourceDictionary x:Key="Light">
                  <SolidColorBrush x:Key="BgCanvas" Color="#FFFAFAFA" />
                  <SolidColorBrush x:Key="AccentPrimary" Color="#FF0EA5E9" />
                </ResourceDictionary>
                <ResourceDictionary x:Key="Dark">
                  <SolidColorBrush x:Key="BgCanvas" Color="#FF171717" />
                  <SolidColorBrush x:Key="AccentPrimary" Color="#FF38BDF8" />
                </ResourceDictionary>
              </ResourceDictionary.ThemeDictionaries>
              """
            : path.EndsWith("README.md", StringComparison.OrdinalIgnoreCase)
                ? """
                  # ZCode Avalonia

                  原生跨平台桌面客户端（**.NET 10 NativeAOT + Avalonia 11**），提供低延迟流式会话与独立多标签文件工作台。

                  ## 核心特性

                  - **Quiet Precision 设计系统**：浅色 / 深色双主题统一表面层级与无跳动交互
                  - **独立文件标签页**：点击目录树中的任意文件直接打开独立标签，保留目录树上下文
                  - **原生 Markdown 渲染**：支持标题、列表、表格、引用与语法高亮代码块，可一键切换 `预览 / 源码`

                  > [!TIP]
                  > 在源码模式下按 `Ctrl+S` 即可直接保存修改回工作区。

                  | 指标 | Linux x64 | Windows 11 x64 |
                  | :--- | ---: | ---: |
                  | 冷启动首帧 | 286 ms | 418 ms |
                  | 空闲内存 | 226.4 MB | 214.9 MB |
                  | 1k 历史流式刷新 | 0.10 ms | 0.08 ms |

                  ```csharp
                  // 点击文件即可打开独立标签页，Markdown 默认进入渲染预览
                  await viewModel.Files.OpenFileAsync("README.md");
                  ```
                  """
                : """
                  namespace ZCode.App.Views.Shell;

                  public partial class TitleBarView : UserControl
                  {
                      public TitleBarView() => InitializeComponent();
                  }
                  """;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new FsReadResult
        {
            Path = path,
            RelativePath = path,
            Content = content,
            Offset = 0,
            BytesRead = content.Length,
            TotalBytes = content.Length,
            Truncated = false,
            IsBinary = false,
            MtimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        }));
    }

    private void HandleRichFsSearch(RpcRequestEnvelope request)
    {
        var query = ReadString(request, "query") ?? string.Empty;
        var root = _projects[0].PrimaryRoot;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new FsSearchResult
        {
            Query = query,
            Mode = "content",
            Items =
            [
                new FsSearchItemDto
                {
                    Path = Path.Combine(root, "src/ZCode.Controls/Themes/ThemeTokens.axaml"),
                    RelativePath = "src/ZCode.Controls/Themes/ThemeTokens.axaml",
                    Line = 12,
                    Preview = "BgCanvas = #FAFAFA / #171717",
                },
                new FsSearchItemDto
                {
                    Path = Path.Combine(root, "src/ZCode.ViewModels/Shell/WorkbenchLayoutViewModel.cs"),
                    RelativePath = "src/ZCode.ViewModels/Shell/WorkbenchLayoutViewModel.cs",
                    Line = 34,
                    Preview = "DefaultSidebarWidth = 264",
                },
            ],
        }));
    }

    private TaskGroupStructureDto MockTaskGroups() => new()
    {
        Groups =
        [
            new TaskGroupDto
            {
                Id = "g-ui", Title = "M7.0 UI 脚手架", Color = "violet",
                CreatedAt = 1, UpdatedAt = 2,
            },
            new TaskGroupDto
            {
                Id = "g-rpc", Title = "RPC 收尾", Color = "sky",
                CreatedAt = 1, UpdatedAt = 2,
            },
        ],
        Members =
        [
            new TaskGroupMemberDto
            {
                GroupId = "g-ui", WorkspaceKey = _projects[0].PrimaryRoot,
                TaskId = "task-001", SortOrder = 1,
            },
            new TaskGroupMemberDto
            {
                GroupId = "g-ui", WorkspaceKey = _projects[0].PrimaryRoot,
                TaskId = "task-002", SortOrder = 2,
            },
            new TaskGroupMemberDto
            {
                GroupId = "g-rpc", WorkspaceKey = _projects[0].PrimaryRoot,
                TaskId = "task-003", SortOrder = 1,
            },
        ],
        Order =
        [
            new TaskGroupOrderDto { Type = "group", Key = "g-ui", SortOrder = 1 },
            new TaskGroupOrderDto { Type = "group", Key = "g-rpc", SortOrder = 2 },
        ],
    };

    private void HandleGitStatus(RpcRequestEnvelope request)
    {
        GitChangeDto[] changes;
        lock (_stateGate) changes = _gitChanges.ToArray();

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new GitStatusResult
        {
            Status = new GitStatusDto
            {
                WorkspacePath = _projects[0].PrimaryRoot,
                RepoRoot = _projects[0].PrimaryRoot,
                BranchName = "main",
                TrackingBranchName = "origin/main",
                HeadRefType = "branch",
                Ahead = 1,
                Behind = 0,
                IsDirty = changes.Length > 0,
                IsGitAvailable = true,
                IsRepository = true,
            },
            Changes = changes,
            Revision = _gitRevision,
        }));
    }

    private void HandleGitDiff(RpcRequestEnvelope request)
    {
        var path = ReadString(request, "path") ?? "README.md";
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new GitDiffResult
        {
            Path = path,
            Availability = "patch",
            Patch = $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1,2 @@\n line\n+mock diff\n",
        }));
    }

    private void HandleGitStage(RpcRequestEnvelope request, bool staged)
    {
        var paths = ReadStringArray(request, "paths");
        lock (_stateGate)
        {
            for (int i = 0; i < _gitChanges.Count; i++)
            {
                var change = _gitChanges[i];
                if (paths.Count > 0 && !paths.Contains(change.Path) && !paths.Contains(change.RepoRelativePath))
                {
                    continue;
                }

                _gitChanges[i] = change with
                {
                    Section = staged ? "staged" : "unstaged",
                    IsStaged = staged,
                    IsUntracked = staged ? false : change.IsUntracked,
                };
            }

            _gitRevision++;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
    }

    private void HandleGitDiscard(RpcRequestEnvelope request)
    {
        var paths = ReadStringArray(request, "paths");
        lock (_stateGate)
        {
            _gitChanges.RemoveAll(change =>
                paths.Count == 0 || paths.Contains(change.Path) || paths.Contains(change.RepoRelativePath));
            _gitRevision++;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
    }

    private void HandleGitCommit(RpcRequestEnvelope request)
    {
        var message = ReadString(request, "message") ?? "chore(mock): commit";
        lock (_stateGate)
        {
            _gitChanges.RemoveAll(change => string.Equals(change.Section, "staged", StringComparison.Ordinal));
            _gitRevision++;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new GitCommitResult
        {
            CommitHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")[..8],
            Message = message,
            Status = new GitStatusDto
            {
                WorkspacePath = _projects[0].PrimaryRoot,
                RepoRoot = _projects[0].PrimaryRoot,
                BranchName = "main",
                IsGitAvailable = true,
                IsRepository = true,
            },
        }));
    }

    private void HandleWorktreeCreate(RpcRequestEnvelope request)
    {
        var source = ReadString(request, "sourcePath")
            ?? ReadString(request, "workspacePath")
            ?? _projects[0].PrimaryRoot;
        var bucket = Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(Path.GetTempPath(), "zcode-mock-worktrees", bucket, "repo");
        var entry = new WorktreeEntryDto
        {
            Path = path,
            Bucket = bucket,
            SourceRoot = source,
            Head = "deadbeef",
            State = "ok",
            Dirty = false,
            OnlyIgnored = false,
        };

        lock (_stateGate) _worktrees.Add(entry);

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new WorktreeCreateResult
        {
            Ok = true,
            Worktree = entry,
            Cwd = path,
        }));
    }

    private void HandleWorktreeRemove(RpcRequestEnvelope request)
    {
        var path = ReadString(request, "path") ?? string.Empty;
        bool removed;
        lock (_stateGate) removed = _worktrees.RemoveAll(entry => entry.Path == path) > 0;

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new WorktreeRemoveResult
        {
            Ok = removed,
            Error = removed ? null : new WorktreeErrorDto { Code = "not-managed" },
        }));
    }

    private void HandlePtyOpen(RpcRequestEnvelope request)
    {
        var ptyId = "pty-" + Interlocked.Increment(ref _ptyCounter);
        string cwd;
        lock (_stateGate)
        {
            _ptySessions.Add(ptyId);
            cwd = ReadString(request, "cwd") ?? _projects[0].PrimaryRoot;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new PtyOpenResult
        {
            PtyId = ptyId,
            Shell = "mock-shell",
            Cols = ReadInt(request, "cols") ?? 120,
            Rows = ReadInt(request, "rows") ?? 32,
            Cwd = cwd,
        }));

        EnqueuePtyData(ptyId, "mock-pty ready\r\n");
    }

    private void HandlePtyWrite(RpcRequestEnvelope request)
    {
        var ptyId = ReadString(request, "ptyId") ?? string.Empty;
        var data = ReadString(request, "data") ?? string.Empty;
        bool known;
        lock (_stateGate) known = _ptySessions.Contains(ptyId);
        if (!known)
        {
            EnqueueError(request.Id, RpcErrorCodes.InternalError, $"pty '{ptyId}' not found", DomainErrorCodes.PtyNotFound);
            return;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new PtyWriteResult
        {
            Ok = true,
            Bytes = data.Length,
        }));

        // Echo + a fake prompt so terminal rendering can be asserted offline.
        EnqueuePtyData(ptyId, data);
        if (data.EndsWith('\n') || data.EndsWith('\r'))
        {
            EnqueuePtyData(ptyId, "mock-output\r\nmock-pty> ");
        }
    }

    private void HandlePtyClose(RpcRequestEnvelope request)
    {
        var ptyId = ReadString(request, "ptyId") ?? string.Empty;
        bool removed;
        lock (_stateGate) removed = _ptySessions.Remove(ptyId);

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new PtyCloseResult
        {
            Ok = true,
            Closed = removed,
        }));

        if (removed)
        {
            EnqueueEvent(DomainProtocol.Events.PtyExit, new PtyExitParams { PtyId = ptyId, Code = 0 });
        }
    }

    private void EnqueuePtyData(string ptyId, string data)
    {
        EnqueueEvent(DomainProtocol.Events.PtyData, new PtyDataParams
        {
            PtyId = ptyId,
            ChunkSeq = Interlocked.Increment(ref _ptyChunkSeq),
            Data = data,
        });
    }

    /// <summary>Test hook: emit a <c>evt.task.index</c> change set.</summary>
    public void EmitTaskIndex(params string[] changedTaskIds) =>
        EnqueueEvent(DomainProtocol.Events.TaskIndex, new TaskIndexParams
        {
            Revision = _gitRevision,
            ChangedTaskIds = changedTaskIds,
        });
}
