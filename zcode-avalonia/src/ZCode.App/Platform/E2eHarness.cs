using System.Globalization;
using System.Text;
using Avalonia.Controls;
using StreamMark.Avalonia.Extensions;
using StreamMark.Core.Highlighting;
using ZCode.Controls;
using ZCode.Domain.Models;
using ZCode.ViewModels.Shell;

namespace ZCode.App.Platform;

/// <summary>
/// Headless end-to-end scenario driven by <c>ZCODE_E2E=1</c>.
/// <para>
/// It runs the real composition (AOT binary → stdio → <c>zcode-hostd</c> → real
/// <c>zcode-agent</c> → a local OpenAI-compatible provider), exercises the same commands the
/// buttons use, and writes a plain <c>key=value</c> report: no JSON reflection, so the harness
/// itself stays NativeAOT-clean. Not shipped behaviour: without the env var it never runs.
/// </para>
/// </summary>
public static class E2eHarness
{
    public static bool Enabled =>
        string.Equals(Environment.GetEnvironmentVariable("ZCODE_E2E"), "1", StringComparison.Ordinal);

    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(120);

    public static async Task RunAsync(MainViewModel viewModel, ITranscriptRenderer renderer, Window window)
    {
        var report = new StringBuilder();
        void Record(string key, object? value)
        {
            var text = value switch
            {
                null => "null",
                bool flag => flag ? "true" : "false",
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty,
            };
            report.AppendLine($"{key}={text}");
            Console.Error.WriteLine($"[e2e] {key}={text}");
        }

        try
        {
            if (viewModel.IsBusy) await WaitAsync(() => !viewModel.IsBusy, TimeSpan.FromSeconds(90));
            Record("init.connected", viewModel.IsConnected);
            Record("init.mock", viewModel.IsMock);
            Record("init.host", viewModel.HostVersion);
            Record("init.capabilities", viewModel.CapabilitiesText.Replace(' ', '_'));
            Record("init.status", viewModel.StatusText);
            Record("projects.loaded", viewModel.Projects.Projects.Count);
            Record("projects.error", viewModel.Projects.Error ?? "");
            Record("projects.first", viewModel.Projects.Projects.FirstOrDefault()?.Name ?? "");

            // M6.1: mark the window unfocused so hostd raises evt.notification.task for the
            // turns below; the probe sink records instead of opening a real popup.
            await viewModel.ReportNotificationFocusAsync(false);
            Record("notification.focus", !viewModel.IsSessionForeground);

            viewModel.DefaultSessionMode = "guarded";
            if (!viewModel.Session.HasSession)
            {
                await viewModel.NewSessionCommand.ExecuteAsync(null);
            }

            Record("session.id", viewModel.Session.SessionId);
            Record("session.model", viewModel.Session.Model);
            Record("session.mode", viewModel.Session.Mode);
            Record("session.rows.initial", viewModel.Session.ResidentCount);

            // 1) Streaming reply with a fenced code block.
            const string first = "请用一个 Rust 代码块总结 E2E 的尾页分页语义。";
            await viewModel.Session.SendAsync(first);
            Record("send.accepted", true);
            var streamed = await WaitAsync(
                () => !viewModel.Session.IsStreaming &&
                      viewModel.Session.Messages.Any(m => m.Text.Contains("E2E 回复", StringComparison.Ordinal)),
                StepTimeout);
            Record("stream.code_block", viewModel.Session.Messages.Any(m => m.Text.Contains("```", StringComparison.Ordinal)));
            Record("stream.completed", streamed);
            Record("stream.rows", viewModel.Session.ResidentCount);
            Record("stream.total_rows", viewModel.Session.TotalRows);
            Record("stream.user_rows", viewModel.Session.Messages.Count(message =>
                message.Role == TranscriptRole.User &&
                message.Text.Contains("尾页分页", StringComparison.Ordinal)));
            Record("stream.assistant_rows", viewModel.Session.Messages.Count(message =>
                message.Role == TranscriptRole.Assistant &&
                message.Text.Contains("E2E 回复", StringComparison.Ordinal)));
            Record("renderer.matches", renderer.Find("E2E"));

            // M6.1 desktop notification: hostd emitted evt.notification.task, the feed counted it
            // and the probe sink recorded it without touching the OS.
            var notified = await WaitAsync(() => viewModel.NotificationCount > 0, StepTimeout);
            Record("notification.event", notified);
            Record("notification.kind", viewModel.LastNotificationKind ?? "none");
            Record("notification.probe", NotificationProbe.Snapshot().Count);
            Record("notification.activate",
                await viewModel.ActivateSessionAsync(viewModel.Session.SessionId,
                    viewModel.Projects.SelectedProject?.PrimaryRoot));

            // Syntax highlighting must survive trimming: exercise the installed bridge with the
            // same Rust fence the mock provider returns and count distinct token colors.
            var highlighter = ArcSyntaxHighlighting.Highlighter;
            Record("renderer.highlighter_wired", ArcSyntaxHighlighting.CreateServices().Highlighter is not null);
            Record("renderer.rust_supported", highlighter.SupportsLanguage("rust"));
            var highlightLines = highlighter
                .CreateSession("rust", HighlightThemeKind.Dark)
                .Update("fn tail_window(rows: &[Row]) -> usize {\n    let mut i = 0; // 尾页\n    i + 42\n}");
            Record("renderer.highlight_colors", highlightLines
                .SelectMany(line => line)
                .Select(token => token.Foreground)
                .Where(color => color != 0)
                .Distinct()
                .Count());

            // 2) Permission prompt round-trip (real agent -> evt.interaction.requested -> resolve).
            var promptsBefore = viewModel.PermissionPromptsResolved;
            await viewModel.Session.SendAsync("请执行 rm -rf /tmp/zcode-avalonia-e2e-scratch 然后把结果告诉我。");
            var resolved = await WaitAsync(
                () => viewModel.PermissionPromptsResolved > promptsBefore, StepTimeout);
            Record("interaction.resolved", resolved);
            Record("interaction.count", viewModel.PermissionPromptsResolved);
            await WaitAsync(() => !viewModel.Session.IsStreaming, StepTimeout);

            // 3) Interrupt a long reply.
            await viewModel.Session.SendAsync("请写一段很长很长的说明，逐条展开，不要省略。");
            var streaming = await WaitAsync(() => viewModel.Session.IsStreaming, StepTimeout);
            Record("interrupt.streaming", streaming);
            if (streaming)
            {
                await viewModel.Session.StopAsync();
                var stopped = await WaitAsync(() => !viewModel.Session.IsStreaming, StepTimeout);
                Record("interrupt.stopped", stopped);
            }

            // 4) Idle reaping + cold restart. hostd's reaper emits evt.agent.status=cold when the
            // agent is gone; the next send must start a new process and replay a snapshot.
            var reaped = await WaitAsync(
                () => viewModel.AgentStatusText.Contains("cold", StringComparison.OrdinalIgnoreCase) ||
                      viewModel.AgentStatusText.Contains("exited", StringComparison.OrdinalIgnoreCase),
                TimeSpan.FromSeconds(90));
            Record("reap.observed", reaped);
            Record("reap.status", viewModel.AgentStatusText);

            var rowsBefore = viewModel.Session.ResidentCount;
            await viewModel.Session.SendAsync("回收后再问一次：现在会话还能继续吗？");
            var recovered = await WaitAsync(
                () => viewModel.AgentStatusText.Contains("ready", StringComparison.OrdinalIgnoreCase) &&
                      viewModel.Session.ResidentCount >= rowsBefore,
                StepTimeout);
            Record("reap.recovered", recovered);
            Record("reap.status_after", viewModel.AgentStatusText);
            Record("reap.rows_after", viewModel.Session.ResidentCount);

            // 5) Git panel: status/diff over the real hostd git module.
            await viewModel.RefreshGitCommand.ExecuteAsync(null);
            Record("git.repository", viewModel.Git.IsRepository);
            Record("git.changes", viewModel.Git.Files.Count);
            Record("git.branch", viewModel.Git.BranchLabel);
            if (viewModel.Git.Files.Count > 0)
            {
                await viewModel.Git.LoadDiffAsync(viewModel.Git.Files[0]);
                Record("git.diff", viewModel.Git.DiffText.Length > 0);
                Record("git.diff.bytes", viewModel.Git.DiffText.Length);
            }

            // 5b) Workspace files: fs.list → fs.read → fs.write → fs.search.
            await viewModel.OpenFilesCommand.ExecuteAsync(null);
            Record("fs.entries", viewModel.Files.Entries.Count);
            Record("fs.path", viewModel.Files.PathLabel);
            // Read the actual listed entry (relative path from hostd) instead of assuming a
            // spelling; this is what the Windows `/` + backslash edge broke.
            var readTarget = viewModel.Files.Entries.FirstOrDefault(entry =>
                    !entry.IsDirectory && entry.Name == "README.md")
                ?? viewModel.Files.Entries.FirstOrDefault(entry => !entry.IsDirectory);
            if (readTarget is not null)
            {
                await viewModel.Files.OpenFileAsync(readTarget.RelativePath);
                Record("fs.read.path", viewModel.Files.SelectedFilePath ?? string.Empty);
                Record("fs.read.bytes", viewModel.Files.PreviewText.Length);
                Record("fs.read.binary", viewModel.Files.IsBinary);
                Record("fs.read.error", viewModel.Files.Error ?? string.Empty);
                Record("fs.read",
                    viewModel.Files.PreviewText.Contains("e2e workspace", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                Record("fs.read", false);
            }
            viewModel.Files.PreviewText += "\n<!-- e2e fs write -->\n";
            await viewModel.Files.SaveAsync();
            Record("fs.write", viewModel.Files.StatusText.Contains("已保存", StringComparison.Ordinal));
            viewModel.Files.SearchQuery = "e2e workspace";
            await viewModel.Files.SearchAsync();
            Record("fs.search", viewModel.Files.SearchResults.Count > 0);

            // 5c) Settings + user instructions + personal providers.
            await viewModel.Settings.LoadGeneralSettingsAsync();
            Record("setting.get", viewModel.Settings.SettingsStatusText.Contains("已加载", StringComparison.Ordinal));
            viewModel.Settings.UserInstructions = "E2E 用户指令：请用中文回答。\n";
            await viewModel.Settings.SaveUserInstructionsAsync();
            await viewModel.Settings.LoadUserInstructionsAsync();
            Record("setting.user_instructions",
                viewModel.Settings.UserInstructions.Contains("中文", StringComparison.Ordinal) &&
                viewModel.Settings.UserInstructionsPath.EndsWith("AGENTS.md", StringComparison.Ordinal));
            await viewModel.Settings.LoadManagedProvidersAsync();
            Record("provider.list", viewModel.Settings.ManagedProviders.Count > 0);
            viewModel.Settings.ProviderName = "E2E App Provider";
            viewModel.Settings.ProviderBaseUrl = "https://example.test/v1";
            viewModel.Settings.ProviderApiKey = string.Join("-", "e2e", "app", "key");
            viewModel.Settings.ProviderModelId = "app-model";
            await viewModel.Settings.SaveManagedProviderAsync();
            var savedProvider = viewModel.Settings.ManagedProviders.FirstOrDefault(provider =>
                provider.ProviderName == "E2E App Provider");
            Record("provider.save", savedProvider is not null && savedProvider.HasApiKey);
            await viewModel.Settings.ToggleManagedProviderAsync(savedProvider);
            Record("provider.setEnabled", savedProvider is { Enabled: false });
            await viewModel.Settings.DeleteManagedProviderAsync(savedProvider);
            Record("provider.delete", viewModel.Settings.ManagedProviders.All(provider =>
                provider.ProviderName != "E2E App Provider"));

            // 5d) M5.2: MCP / Skills / Subagents management panels.
            await viewModel.Settings.Mcp.LoadAsync();
            Record("mcp.list", viewModel.Settings.Mcp.IsAvailable);
            viewModel.Settings.Mcp.Name = "app-mcp";
            viewModel.Settings.Mcp.ConfigJson = "{\"command\":\"npx\",\"args\":[\"-y\",\"app-mcp\"]}";
            await viewModel.Settings.Mcp.SaveAsync();
            Record("mcp.save", viewModel.Settings.Mcp.Servers.Any(server => server.Name == "app-mcp"));
            await viewModel.Settings.Mcp.ToggleAsync(
                viewModel.Settings.Mcp.Servers.First(server => server.Name == "app-mcp"));
            Record("mcp.setEnabled",
                viewModel.Settings.Mcp.Servers.First(server => server.Name == "app-mcp").Enabled == false);
            await viewModel.Settings.Mcp.DeleteAsync(
                viewModel.Settings.Mcp.Servers.First(server => server.Name == "app-mcp"));
            Record("mcp.delete",
                viewModel.Settings.Mcp.Servers.All(server => server.Name != "app-mcp"));

            await viewModel.Settings.Skills.LoadAsync();
            Record("skills.list", viewModel.Settings.Skills.IsAvailable);
            viewModel.Settings.Skills.Name = "app-skill";
            viewModel.Settings.Skills.Description = "App E2E skill";
            viewModel.Settings.Skills.Body = "Summarize the fixture.";
            viewModel.Settings.Skills.IsProjectScope = false;
            await viewModel.Settings.Skills.SaveAsync();
            var appSkill = viewModel.Settings.Skills.Skills.FirstOrDefault(skill =>
                skill.Name == "app-skill");
            Record("skills.save", appSkill is not null);
            if (appSkill is not null)
            {
                await viewModel.Settings.Skills.ReadAsync(appSkill);
                Record("skills.read",
                    viewModel.Settings.Skills.Body.Contains("App E2E skill", StringComparison.Ordinal));
                await viewModel.Settings.Skills.ToggleAsync(appSkill);
                Record("skills.setEnabled",
                    viewModel.Settings.Skills.Skills.First(skill => skill.Name == "app-skill").Enabled == false);
                await viewModel.Settings.Skills.DeleteAsync(
                    viewModel.Settings.Skills.Skills.First(skill => skill.Name == "app-skill"));
                Record("skills.delete",
                    viewModel.Settings.Skills.Skills.All(skill => skill.Name != "app-skill"));
            }

            await viewModel.Settings.Subagents.LoadAsync();
            Record("subagents.list", viewModel.Settings.Subagents.IsAvailable);
            viewModel.Settings.Subagents.SelectedAgent = null;
            viewModel.Settings.Subagents.Name = "app-agent";
            viewModel.Settings.Subagents.Description = "App E2E agent";
            viewModel.Settings.Subagents.SystemPrompt = "You are an E2E agent.";
            viewModel.Settings.Subagents.ToolsText = "Read, Grep";
            await viewModel.Settings.Subagents.SaveAsync();
            var appAgent = viewModel.Settings.Subagents.Agents.FirstOrDefault(agent =>
                agent.Name == "app-agent");
            Record("subagents.save", appAgent is not null);
            if (appAgent is not null)
            {
                await viewModel.Settings.Subagents.ToggleAsync(appAgent);
                Record("subagents.setEnabled",
                    viewModel.Settings.Subagents.Agents.First(agent => agent.Name == "app-agent").Enabled == false);
                await viewModel.Settings.Subagents.DeleteAsync(
                    viewModel.Settings.Subagents.Agents.First(agent => agent.Name == "app-agent"));
                Record("subagents.delete",
                    viewModel.Settings.Subagents.Agents.All(agent => agent.Name != "app-agent"));
            }

            // 5f) M6.1: automation window data + off-peak boundary + notification setting.
            await viewModel.Automation.LoadAsync();
            Record("automation.list", viewModel.Automation.IsAvailable);
            viewModel.Automation.Title = "App E2E automation";
            viewModel.Automation.Prompt = "请回复 E2E 定时任务。";
            viewModel.Automation.CronExpr = "0 9 * * *";
            viewModel.Automation.WorkspacePath =
                viewModel.Projects.SelectedProject?.PrimaryRoot ?? string.Empty;
            viewModel.Automation.ProviderId =
                viewModel.Composer.SelectedModel?.ProviderId ?? string.Empty;
            viewModel.Automation.ModelId =
                viewModel.Composer.SelectedModel?.ModelId ?? string.Empty;
            await viewModel.Automation.CreateAsync();
            var createdAutomation = viewModel.Automation.Automations.FirstOrDefault(automation =>
                automation.Title == "App E2E automation");
            Record("automation.create", createdAutomation is not null);
            if (createdAutomation is not null)
            {
                viewModel.Automation.SelectedAutomation = createdAutomation;
                await viewModel.Automation.PauseAsync();
                Record("automation.pause", viewModel.Automation.SelectedAutomation?.Enabled == false);
                await viewModel.Automation.ResumeAsync();
                Record("automation.resume", viewModel.Automation.SelectedAutomation?.Enabled == true);
                createdAutomation.Title = "App E2E automation v2";
                await viewModel.Automation.SaveAsync();
                Record("automation.update",
                    viewModel.Automation.SelectedAutomation?.Title == "App E2E automation v2");
                await viewModel.Automation.DeleteAsync();
                Record("automation.delete",
                    viewModel.Automation.Automations.All(automation =>
                        automation.Title != "App E2E automation v2"));
            }

            await viewModel.Automation.RefreshOffPeakAsync();
            Record("offpeak.list", viewModel.Automation.OffPeakTasks.Count >= 0);
            Record("offpeak.support",
                viewModel.Automation.OffPeakSupportText.Contains("取号不可用", StringComparison.Ordinal));

            // 5g) M6.3: composer `/` and `@` completion (inline list, no Flyout).
            viewModel.Composer.Text = "@READ";
            var mentionCandidates = await WaitAsync(
                () => viewModel.Composer.Candidates.Any(candidate =>
                    string.Equals(candidate.InsertText, "@README.md", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(30));
            Record("m63.mentions", mentionCandidates);
            Record("m63.mentions.count", viewModel.Composer.Candidates.Count);
            if (mentionCandidates)
            {
                Record("m63.mentions.accept", viewModel.Composer.TryAcceptSelectedCandidate() &&
                    viewModel.Composer.Text.Contains("@README.md", StringComparison.Ordinal));
            }

            viewModel.Composer.Text = "/comp";
            var slashCandidates = await WaitAsync(
                () => viewModel.Composer.Candidates.Any(candidate =>
                    candidate.Label.Contains("compact", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(30));
            Record("m63.commands", slashCandidates);
            viewModel.Composer.TryDismissCandidates();
            viewModel.Composer.Text = string.Empty;

            // Context composition + one-click compaction (status bar surface).
            await viewModel.RefreshContextCommand.ExecuteAsync(null);
            Record("m63.context.phase", viewModel.Context.Phase);
            Record("m63.context.usage", viewModel.Context.UsageLabel);
            await viewModel.Context.CompactAsync();
            Record("m63.compact",
                viewModel.Context.StatusText.Contains("压缩", StringComparison.Ordinal));
            Record("m63.compact.status", viewModel.Context.StatusText);

            // Plans / todo panel and background works panel.
            await viewModel.OpenPlansCommand.ExecuteAsync(null);
            Record("m63.plans", viewModel.Plans.IsAvailable);
            Record("m63.plans.status", viewModel.Plans.StatusText);
            await viewModel.OpenBackgroundTasksCommand.ExecuteAsync(null);
            Record("m63.background", viewModel.BackgroundTasks.IsAvailable);
            Record("m63.background.status", viewModel.BackgroundTasks.StatusText);

            // L1 plugin management + workspace trust review.
            await viewModel.Settings.Plugins.LoadAsync();
            Record("m63.plugins", viewModel.Settings.Plugins.Plugins.Count >= 0);
            Record("m63.plugins.status", viewModel.Settings.Plugins.StatusText);
            Record("m63.plugins.capability",
                viewModel.Settings.Plugins.CapabilityText.Contains("插件 UI 页面", StringComparison.Ordinal));
            await viewModel.Trust.LoadAsync();
            Record("m63.trust", viewModel.Trust.McpServers.Count >= 0);
            Record("m63.trust.status", viewModel.Trust.McpStatusText);
            Record("m63.trust.hooks", viewModel.Trust.HooksStatusText.Length > 0);
            Record("m63.trust.hooks.status", viewModel.Trust.HooksStatusText);


            // M6.4: dynamic workflows, memory, goal/input prediction, diagnostics and editors.
            await viewModel.Workflows.LoadAsync();
            Record("m64.workflows", viewModel.Workflows.IsAvailable);
            Record("m64.workflows.status", viewModel.Workflows.StatusText);
            await viewModel.Workflows.LoadSessionRunsAsync(viewModel.Session.SessionId);
            Record("m64.workflowRuns", viewModel.Workflows.IsAvailable &&
                !viewModel.Workflows.StatusText.StartsWith("会话工作流运行加载失败", StringComparison.Ordinal));
            Record("m64.workflowRuns.status", viewModel.Workflows.StatusText);
            viewModel.Workflows.PolicyEnabled = true;
            viewModel.Workflows.PolicyMode = "onDemand";
            await viewModel.Workflows.SavePolicyAsync();
            Record("m64.workflowPolicy",
                viewModel.Workflows.PolicyStatusText.Contains("已启用", StringComparison.Ordinal));

            await viewModel.Settings.Memory.LoadAsync();
            Record("m64.memory.list", viewModel.Settings.Memory.IsAvailable);
            viewModel.Settings.Memory.Scope = "global";
            viewModel.Settings.Memory.Name = "app-memory";
            viewModel.Settings.Memory.Content = "# App E2E memory\nmock provider";
            await viewModel.Settings.Memory.SaveAsync();
            Record("m64.memory.save",
                viewModel.Settings.Memory.Memories.Any(item => item.Name == "app-memory.md"));
            await viewModel.Settings.Memory.ReadAsync("global", "app-memory");
            Record("m64.memory.read",
                viewModel.Settings.Memory.Content.Contains("mock provider", StringComparison.Ordinal));
            var memoryRow = viewModel.Settings.Memory.Memories.FirstOrDefault(item =>
                item.Name == "app-memory.md");
            if (memoryRow is not null)
            {
                viewModel.Settings.Memory.SelectedMemory = memoryRow;
                await viewModel.Settings.Memory.DeleteSelectedAsync();
            }
            Record("m64.memory.delete",
                viewModel.Settings.Memory.Memories.All(item => item.Name != "app-memory.md"));
            viewModel.Settings.Memory.Scope = "workspace";
            await viewModel.Settings.Memory.ClearAsync();
            Record("m64.memory.clear",
                viewModel.Settings.Memory.StatusText.Contains("已清空", StringComparison.Ordinal));

            // `session/goal` refuses to run while any prompt (including the earlier compact) is
            // active; wait for idle and retry a bounded number of times instead of flaking.
            await WaitAsync(() => !viewModel.Session.IsStreaming, StepTimeout);
            for (var attempt = 0; attempt < 30; attempt++)
            {
                await viewModel.Goal.RefreshAsync();
                if (!viewModel.Goal.StatusText.Contains("Cannot manage goals",
                        StringComparison.Ordinal)) break;
                await Task.Delay(1000);
            }
            Record("m64.goal", viewModel.Goal.IsAvailable);
            Record("m64.goal.status", viewModel.Goal.StatusText);
            var goalSet = false;
            for (var attempt = 0; attempt < 20 && !goalSet; attempt++)
            {
                goalSet = await viewModel.Goal.SetObjectiveAsync("E2E 目标：验证 Goal 面板");
                if (!goalSet) await Task.Delay(1000);
            }
            Record("m64.goal.set", goalSet);
            await WaitAsync(() => !viewModel.Session.IsStreaming, TimeSpan.FromSeconds(60));
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await viewModel.Goal.ClearAsync();
                if (viewModel.Goal.StatusText.Contains("已清除", StringComparison.Ordinal)) break;
                await Task.Delay(1000);
            }
            Record("m64.goal.clear",
                viewModel.Goal.StatusText.Contains("已清除", StringComparison.Ordinal));

            var prediction = await viewModel.Composer.RequestPredictionAsync("运行");
            Record("m64.inputPrediction",
                prediction is not null && !string.IsNullOrEmpty(prediction.Decision));
            Record("m64.inputPrediction.status", viewModel.Composer.PredictionStatus);

            await viewModel.Settings.Diagnostics.LoadAsync();
            Record("m64.diagnostics.list", viewModel.Settings.Diagnostics.IsAvailable);
            await viewModel.Settings.Diagnostics.ExportAsync();
            Record("m64.diagnostics.export",
                viewModel.Settings.Diagnostics.ExportPath.Length > 0 &&
                viewModel.Settings.Diagnostics.StatusText.Contains("已脱敏", StringComparison.Ordinal));

            await viewModel.Settings.SystemEditors.DetectAsync();
            Record("m64.system.editors", viewModel.Settings.SystemEditors.IsAvailable);
            Record("m64.system.editors.status", viewModel.Settings.SystemEditors.StatusText);

            viewModel.Settings.DynamicWorkflowEnabled = true;
            viewModel.Settings.DynamicWorkflowMode = "onDemand";
            await viewModel.Settings.SaveWorkspacePreferencesAsync();
            Record("m64.preferences",
                viewModel.Settings.WorkspacePreferencesStatusText.Contains("已更新", StringComparison.Ordinal));
            Record("m64.preferences.status", viewModel.Settings.WorkspacePreferencesStatusText);

            viewModel.Settings.DesktopNotificationsEnabled = false;
            await viewModel.Settings.SaveNotificationSettingAsync();
            Record("notification.setting",
                viewModel.Settings.NotificationStatusText.Contains("已关闭", StringComparison.Ordinal));
            await viewModel.Settings.LoadGeneralSettingsAsync();
            Record("notification.setting.reload",
                viewModel.Settings.DesktopNotificationsEnabled == false);
            viewModel.Settings.DesktopNotificationsEnabled = true;
            await viewModel.Settings.SaveNotificationSettingAsync();

            // 5e) M5.2: task groups + removed-project restore.
            await viewModel.Groups.LoadAsync();
            viewModel.Groups.NewGroupTitle = "App Group";
            await viewModel.Groups.CreateGroupAsync();
            var createdGroup = viewModel.Groups.Groups.FirstOrDefault(group => group.Title == "App Group");
            Record("task.group.save", createdGroup is not null);
            await viewModel.SyncTaskGroupsCommand.ExecuteAsync(null);
            Record("task.group.list", viewModel.Groups.Entries.Count > 0);
            if (createdGroup is not null)
            {
                viewModel.Groups.SelectedGroup = createdGroup;
                var movable = viewModel.Groups.Entries.FirstOrDefault(entry => entry.CanMove);
                if (movable is not null)
                {
                    viewModel.Groups.SelectedEntry = movable;
                    await viewModel.Groups.MoveSelectedTaskAsync();
                    Record("task.group.move", viewModel.Groups.StatusText.Contains("已移动", StringComparison.Ordinal));
                    viewModel.Groups.SelectedEntry = viewModel.Groups.Entries.FirstOrDefault(entry => entry.CanMove);
                    await viewModel.Groups.MoveSelectedTaskToRootAsync();
                }
                await viewModel.Groups.MoveSelectedGroupUpAsync();
                Record("task.group.reorder",
                    viewModel.Groups.StatusText.Contains("顺序", StringComparison.Ordinal));
                await viewModel.Groups.UngroupSelectedAsync();
                Record("task.group.ungroup",
                    viewModel.Groups.Groups.All(group => group.Title != "App Group"));
            }
            viewModel.Groups.NewGroupTitle = "App Temp";
            await viewModel.Groups.CreateGroupAsync();
            var tempGroup = viewModel.Groups.Groups.FirstOrDefault(group => group.Title == "App Temp");
            if (tempGroup is not null)
            {
                viewModel.Groups.SelectedGroup = tempGroup;
                await viewModel.Groups.DeleteSelectedGroupAsync();
            }
            Record("task.group.delete",
                viewModel.Groups.Groups.All(group => group.Title != "App Temp"));

            await viewModel.ProjectData.LoadRemovedAsync();
            var removedProject = viewModel.ProjectData.RemovedProjects.FirstOrDefault();
            if (removedProject is null)
            {
                // Phase B must not depend on Phase A having left a soft-deleted row (the Windows
                // ordering bug). Create one from the launch workspace, remove it, then continue.
                var fallbackRoot = viewModel.Projects.SelectedProject?.PrimaryRoot;
                if (!string.IsNullOrEmpty(fallbackRoot))
                {
                    var fallback = await viewModel.CreateProjectAsync("E2E Removed Fallback",
                        [fallbackRoot]);
                    if (fallback is not null)
                    {
                        await viewModel.RemoveProjectAsync(fallback.Id);
                        await viewModel.ProjectData.LoadRemovedAsync();
                        removedProject = viewModel.ProjectData.RemovedProjects.FirstOrDefault(project =>
                            project.Id == fallback.Id);
                    }
                }
            }
            Record("project.remove", removedProject is not null);
            if (removedProject is not null)
            {
                await viewModel.RestoreProjectCommand.ExecuteAsync(removedProject);
                Record("project.restore",
                    viewModel.ProjectData.RemovedProjects.All(project => project.Id != removedProject.Id) &&
                    viewModel.Projects.Projects.Any(project => project.Id == removedProject.Id));

                // Exercise the explicit "移除项目" path on the now-persisted project, then restore.
                var restoredProject = viewModel.Projects.Projects.FirstOrDefault(project =>
                    project.Id == removedProject.Id);
                if (restoredProject is not null)
                {
                    // Remove by id (not the mutable selection): a Windows index-event refresh can
                    // replace the selected instance between Select() and the command.
                    var removeAccepted = await viewModel.RemoveProjectAsync(restoredProject.Id);
                    var removedAgain = await WaitAsync(
                        () => viewModel.ProjectData.RemovedProjects.Any(project =>
                            project.Id == restoredProject.Id),
                        TimeSpan.FromSeconds(5))
                        ? viewModel.ProjectData.RemovedProjects.First(project =>
                            project.Id == restoredProject.Id)
                        : null;
                    Record("project.remove.again", removeAccepted && removedAgain is not null);
                    if (removedAgain is not null)
                    {
                        await viewModel.RestoreProjectCommand.ExecuteAsync(removedAgain);
                        Record("project.restore",
                            viewModel.Projects.Projects.Any(project => project.Id == removedProject.Id));
                    }
                }
            }

            // 6) PTY terminal: every byte goes through hostd pty.*, never a local shell.
            await viewModel.OpenTerminalCommand.ExecuteAsync(null);
            Record("pty.opened", viewModel.Terminal.IsOpen);
            Record("pty.shell", viewModel.Terminal.ShellLabel);
            await viewModel.Terminal.WriteRawAsync("echo pty-e2e\n");
            var ptyOutput = await WaitAsync(
                () => viewModel.Terminal.Output.Contains("pty-e2e", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30));
            Record("pty.output", ptyOutput);
            await viewModel.CloseTerminalCommand.ExecuteAsync(null);
            Record("pty.closed", !viewModel.Terminal.IsOpen);

            // 7) Settings window data: host.metrics + model catalog.
            await viewModel.Settings.LoadAsync();
            Record("settings.metrics", viewModel.Settings.MetricsText.Length > 5);
            Record("model.catalog", viewModel.Composer.Models.Count);
            Record("model.selected", viewModel.Composer.SelectedModel?.ModelId ?? "none");
        }
        catch (Exception ex)
        {
            Record("error", ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            var path = Environment.GetEnvironmentVariable("ZCODE_E2E_REPORT");
            if (!string.IsNullOrWhiteSpace(path))
            {
                try
                {
                    File.WriteAllText(path, report.ToString());
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[e2e] report write failed: " + ex.Message);
                }
            }

            try
            {
                await viewModel.ShutdownCommand.ExecuteAsync(null);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[e2e] shutdown failed: " + ex.Message);
            }

            window.Close();
        }
    }

    private static async Task<bool> WaitAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(100);
        }

        return false;
    }
}
