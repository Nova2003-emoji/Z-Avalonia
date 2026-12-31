using System.Globalization;
using System.Text.Json;
using ZCode.Domain.Localization;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Git;
using ZCode.ViewModels.Interaction;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

public sealed class UxPolishRegressionTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "zcode-ux-polish-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void Composer_completion_supports_caret_in_middle_and_click_to_accept()
    {
        var composer = new ComposerViewModel();
        var requests = new List<ComposerCompletionRequest>();
        var movedCarets = new List<int>();
        composer.CompletionRequested += requests.Add;
        composer.CaretMoveRequested += movedCarets.Add;

        composer.Text = "check @READ then summarize";
        // Caret at end ("summarize") does not match a completion token.
        Assert.Empty(requests);

        // Move caret right after "@READ" (index 11).
        composer.UpdateCaretIndex(11);
        var req = Assert.Single(requests);
        Assert.Equal(ComposerCompletionKind.Mention, req.Kind);
        Assert.Equal("READ", req.Query);
        Assert.Equal(6, req.Start);
        Assert.Equal(5, req.Length);

        var candidate = new ComposerCandidateViewModel("file", "README.md", "docs", "@README.md");
        composer.SetCandidates(ComposerCompletionKind.Mention, [
            new ComposerCandidateViewModel("file", "Program.cs", "src", "@Program.cs"),
            candidate,
        ]);

        // Click-to-accept replaces "@READ" without adding a duplicate space before " then"
        // and asks the view to place the caret right after "@README.md".
        Assert.True(composer.TryAcceptCandidate(candidate));
        Assert.Equal("check @README.md then summarize", composer.Text);
        Assert.False(composer.HasCandidates);
        Assert.Equal(16, Assert.Single(movedCarets));
    }

    [Fact]
    public void Composer_completion_does_not_trigger_when_caret_is_before_sigil()
    {
        Assert.False(ComposerCompletion.TryParse("see @README", caretIndex: 4, out _));
        Assert.True(ComposerCompletion.TryParse("see @README", caretIndex: 5, out var atSigil));
        Assert.Equal(ComposerCompletionKind.Mention, atSigil.Kind);
        Assert.Equal(string.Empty, atSigil.Query);
        Assert.Equal(4, atSigil.Start);
        Assert.Equal(7, atSigil.Length);
    }

    [Fact]
    public void FileTreeViewModel_marks_truncated_and_binary_previews_readonly()
    {
        var vm = new FileTreeViewModel(fs: null, () => "/ws");
        vm.SelectedFilePath = "big.log";
        Assert.False(vm.IsPreviewReadOnly);
        Assert.True(vm.CanSave);

        vm.IsTruncated = true;
        Assert.True(vm.IsPreviewReadOnly);
        Assert.False(vm.CanSave);

        vm.IsTruncated = false;
        vm.IsBinary = true;
        Assert.True(vm.IsPreviewReadOnly);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public async Task Automation_edit_editor_and_runs_panel_round_trip()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var vm = new AutomationOffPeakViewModel(stack.AutomationOffPeak);
        await vm.LoadAsync();

        vm.OpenNewEditor();
        Assert.False(vm.IsEditingExisting);
        Assert.Equal("新建定时任务", vm.EditorHeading);
        vm.Title = "每日巡检";
        vm.Prompt = "check repo status";
        vm.CronExpr = "0 9 * * *";
        await vm.SubmitEditorAsync();

        var created = Assert.Single(vm.Automations);
        Assert.False(vm.IsEditorOpen);

        vm.OpenEditEditor(created);
        Assert.True(vm.IsEditingExisting);
        Assert.Equal("编辑定时任务", vm.EditorHeading);
        Assert.Equal("保存", vm.EditorSubmitLabel);
        vm.Title = "每日巡检 v2";
        vm.CronExpr = "30 9 * * *";
        await vm.SubmitEditorAsync();

        Assert.False(vm.IsEditorOpen);
        Assert.False(vm.IsEditingExisting);
        Assert.Equal("每日巡检 v2", created.Title);
        Assert.Equal("30 9 * * *", created.CronExpr);

        await vm.RunAutomationRowAsync(created);
        await vm.ShowRunsForRowAsync(created);
        Assert.True(vm.IsRunsPanelOpen);
        Assert.Contains("每日巡检 v2", vm.RunsPanelTitle, StringComparison.Ordinal);

        // Clicking the same row again collapses the runs panel.
        await vm.ShowRunsForRowAsync(created);
        Assert.False(vm.IsRunsPanelOpen);

        // Deleting the row currently open in edit mode must close the editor instead of targeting another row.
        vm.OpenEditEditor(created);
        Assert.True(vm.IsEditorOpen);
        Assert.True(vm.IsEditingExisting);
        await vm.DeleteAutomationRowAsync(created);
        Assert.False(vm.IsEditorOpen);
        Assert.False(vm.IsEditingExisting);
    }

    [Fact]
    public async Task PluginsViewModel_receives_live_decision_audits_and_unsubscribes_on_dispose()
    {
        Directory.CreateDirectory(_tempDir);
        var storePath = Path.Combine(_tempDir, "plugins.json");
        var secretsPath = Path.Combine(_tempDir, "plugins.secrets.json");
        var reg = new ClientPluginRegistry(storePath, secretsPath);
        reg.Install(ClientPluginIds.AutonomousDecision);
        reg.SaveDecisionConfig(new AutonomousDecisionConfig
        {
            BaseUrl = "http://localhost:8080/v1",
            Model = "decision-test",
            ApplyOnlyInAutonomousMode = true,
            TrustedCommandPrefixes = "git status",
        });

        using var gate = new AutonomousPermissionGate(
            reg,
            _ => new PermissionGateContext("build", "/ws", "Check git"),
            new InlineStubDecisionClient());
        using var vm = new PluginsViewModel(clientPlugins: reg, decisionGate: gate);

        Assert.False(vm.HasRecentDecisionAudits);

        var req = new PermissionRequest(
            InteractionId: "int_live_1",
            RequestId: "int_live_1",
            Kind: PermissionKind.Permission,
            SessionId: "sess_1",
            ToolName: "run_command",
            RiskLevel: "low",
            Question: "Allow git status?",
            Options: [new PermissionOption("allow_once", "Allow once", "allow_once")],
            ExpiresAt: null,
            RawPayloadJson: "{\"command\":\"git status\"}");

        var eval = await gate.EvaluateAsync(req);
        Assert.Equal(PermissionGateOutcome.AutoApprove, eval.Outcome);
        Assert.True(vm.HasRecentDecisionAudits);
        Assert.Single(vm.RecentDecisionAudits);

        vm.Dispose();
        await gate.EvaluateAsync(req with { InteractionId = "int_live_2" });
        // Disposed ViewModel must not mutate its collection after unsubscribe.
        Assert.Single(vm.RecentDecisionAudits);
    }

    [Fact]
    public async Task GitPanel_generate_commit_message_matches_staged_only_parity()
    {
        var recordingGit = new RecordingGitService();
        var panel = new GitPanelViewModel(recordingGit, worktrees: null, () => "/ws");

        await panel.RefreshAsync();
        // No staged files yet → includeUnstaged = true.
        await panel.GenerateCommitMessageAsync();
        Assert.True(recordingGit.LastIncludeUnstaged);

        // Once a file is staged → includeUnstaged = false (matching CommitAsync's stagedOnly: true).
        await panel.StageAsync(panel.Files[0]);
        await panel.GenerateCommitMessageAsync();
        Assert.False(recordingGit.LastIncludeUnstaged);
    }

    private sealed class InlineStubDecisionClient : IDecisionModelClient
    {
        public Task<DecisionModelCallResult> EvaluateAsync(
            AutonomousDecisionConfig config,
            string? apiKey,
            DecisionEvaluationInput input,
            CancellationToken ct = default) =>
            Task.FromResult(new DecisionModelCallResult(
                true, "auto_approve", 0.99, 0.99, 0.01, 0.1, config.Model, 5, null));
    }

    private sealed class RecordingGitService : IGitService
    {
        private bool _staged;
        public bool? LastIncludeUnstaged { get; private set; }

        public Task<GitRepoStatus> GetStatusAsync(string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new GitRepoStatus(
                WorkspacePath: workspacePath ?? "/ws",
                RepoRoot: workspacePath ?? "/ws",
                BranchName: "main",
                TrackingBranchName: null,
                HeadRefType: "branch",
                Ahead: 0,
                Behind: 0,
                IsDirty: true,
                IsGitAvailable: true,
                IsRepository: true,
                Changes:
                [
                    new GitChange(
                        Path: "README.md",
                        RepoRelativePath: "README.md",
                        Section: _staged ? "staged" : "unstaged",
                        Kind: "modified",
                        Added: 1,
                        Removed: 0,
                        IsStaged: _staged,
                        IsUntracked: false,
                        IsConflicted: false),
                ],
                Revision: 1));

        public Task<GitDiff> GetDiffAsync(string path, bool staged, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new GitDiff(path, "patch", string.Empty, null, false));

        public Task StageAsync(IReadOnlyList<string> paths, string? workspacePath = null, CancellationToken ct = default)
        {
            _staged = true;
            return Task.CompletedTask;
        }

        public Task UnstageAsync(IReadOnlyList<string> paths, string? workspacePath = null, CancellationToken ct = default)
        {
            _staged = false;
            return Task.CompletedTask;
        }

        public Task DiscardAsync(IReadOnlyList<string> paths, bool staged, string? workspacePath = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<GitCommitReceipt> CommitAsync(string message, IReadOnlyList<string>? paths = null,
            bool stagedOnly = false, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new GitCommitReceipt("abc1234", message, new GitRepoStatus(
                "/ws", "/ws", "main", null, "branch", 0, 0, false, true, true, [], 2)));

        public Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GitBranch>>([new GitBranch("main", true, null)]);

        public Task<string> GenerateCommitMessageAsync(string? workspacePath = null, string? locale = null,
            bool includeUnstaged = true, CancellationToken ct = default)
        {
            LastIncludeUnstaged = includeUnstaged;
            return Task.FromResult("chore: test commit");
        }
    }

    [Fact]
    public void ContextPanelViewModel_handles_null_categories_without_throwing()
    {
        using var panel = new ContextPanelViewModel(null, () => "s1");
        panel.Apply(new SessionContextCompositionResult
        {
            SessionId = "s1",
            Composition = new ContextCompositionDto
            {
                SessionId = "s1",
                Phase = "request",
                EstimatedTokens = 1200,
                Categories = null!,
            },
        });

        Assert.True(panel.IsAvailable);
        Assert.Empty(panel.Categories);
        Assert.Equal(1200, panel.UsedTokens);
    }

    [Fact]
    public void ContextPanelViewModel_localizes_phase_and_categories_with_clean_shares()
    {
        var previousMode = ZCode.Domain.Localization.AppStrings.Mode;
        try
        {
            ZCode.Domain.Localization.AppStrings.SetMode(ZCode.Domain.Localization.AppStrings.ZhCn);
            using var panel = new ContextPanelViewModel(null, () => "s1");
            panel.Apply(new SessionContextCompositionResult
            {
                SessionId = "s1",
                Composition = new ContextCompositionDto
                {
                    SessionId = "s1",
                    Phase = "draft-preview",
                    EstimatedTokens = 48_900,
                    FreeTokens = 951_100,
                    Model = new ContextCompositionModelDto
                    {
                        ProviderId = "deepseek",
                        ModelId = "v4.1",
                        ContextWindow = 1_000_000,
                    },
                    Categories =
                    [
                        new ContextCompositionCategoryDto { Id = "system_tool_schemas", Tokens = 30_600 },
                        new ContextCompositionCategoryDto { Id = "mcp_tool_schemas", Tokens = 11_800 },
                        new ContextCompositionCategoryDto { Id = "skills", Tokens = 3_200 },
                        new ContextCompositionCategoryDto { Id = "system_prompt", Tokens = 2_000 },
                        new ContextCompositionCategoryDto { Id = "reminders", Tokens = 1_200 },
                    ],
                },
            });

            Assert.Equal("预估", panel.PhaseBadge);
            Assert.Equal("48.9k / 1M", panel.UsedVsTotalLabel);
            Assert.Equal("剩余 951.1k", panel.RemainingLabel);
            Assert.Equal("5%", panel.UsagePercentLabel);
            Assert.Equal(5, panel.Categories.Count);
            Assert.Equal("内置工具", panel.Categories[0].Label);
            Assert.DoesNotContain("schema", panel.Categories[0].Label, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("30.6k", panel.Categories[0].TokensLabel);
            Assert.Equal("63%", panel.Categories[0].SharePercentLabel);
            Assert.False(panel.IsPopoverOpen);
            panel.TogglePopoverCommand.Execute(null);
            Assert.True(panel.IsPopoverOpen);

            ZCode.Domain.Localization.AppStrings.SetMode(ZCode.Domain.Localization.AppStrings.EnUs);
            panel.RefreshLocalizedLabels();
            Assert.Equal("Estimated", panel.PhaseBadge);
            Assert.Equal("951.1k free", panel.RemainingLabel);
            Assert.Equal("Built-in tools", panel.Categories[0].Label);
            Assert.Contains("Click to inspect", panel.ContextTooltip);
        }
        finally
        {
            ZCode.Domain.Localization.AppStrings.SetMode(previousMode);
        }
    }

    [Fact]
    public void ComposerViewModel_reasoning_popover_lists_options_and_selects_level()
    {
        var composer = new ComposerViewModel();
        var model = new ModelDescriptor(
            "p1", "m1", "Model 1", null, Selected: true, Available: true,
            ProviderName: "Provider 1",
            ReasoningLevels: ["low", "medium", "high"],
            CurrentReasoningLevel: "high");
        composer.SetModels([model]);

        Assert.True(composer.HasReasoningLevels);
        Assert.Equal(3, composer.ReasoningLevelOptions.Count);
        Assert.True(composer.ReasoningLevelOptions[2].IsSelected);

        composer.ToggleReasoningMenuCommand.Execute(null);
        Assert.True(composer.IsReasoningMenuOpen);

        string? selectedEvent = null;
        composer.ReasoningLevelChanged += (_, level) => selectedEvent = level;
        composer.SelectReasoningLevelCommand.Execute("medium");

        Assert.False(composer.IsReasoningMenuOpen);
        Assert.Equal("medium", composer.SelectedReasoningLevel);
        Assert.Equal("中", composer.ReasoningLevelLabel);
        Assert.Equal("medium", selectedEvent);
        Assert.True(composer.ReasoningLevelOptions[1].IsSelected);
        Assert.False(composer.ReasoningLevelOptions[2].IsSelected);
    }

    [Fact]
    public void WorkbenchLayoutViewModel_interactive_resize_defers_disk_writes_until_drag_end()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"zcode-layout-{Guid.NewGuid():N}.json");
        try
        {
            var layout = new WorkbenchLayoutViewModel(tempPath);
            layout.BeginInteractiveResize();
            layout.RightDrawerWidth = 500;
            layout.RightDrawerWidth = 540;
            layout.SidebarWidth = 280;
            Assert.False(File.Exists(tempPath));

            layout.EndInteractiveResize();
            Assert.True(File.Exists(tempPath));

            var reloaded = new WorkbenchLayoutViewModel(tempPath);
            Assert.Equal(540, reloaded.RightDrawerWidth);
            Assert.Equal(280, reloaded.SidebarWidth);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task FileTreeViewModel_expands_tree_classifies_file_types_and_toggles_full_viewer()
    {
        var fs = new TreeFakeFsService();
        using var vm = new FileTreeViewModel(fs, () => "/workspace/my-app");
        await vm.LoadAsync();

        Assert.Equal("my-app", vm.WorkspaceName);
        Assert.True(vm.IsShowingDirectory);
        Assert.False(vm.IsViewingFile);
        Assert.Equal(3, vm.Entries.Count); // directory sorted first, then files
        Assert.True(vm.Entries[0].IsDirectory);
        Assert.Equal("src", vm.Entries[0].Name);
        Assert.Equal("IconFolder", vm.Entries[0].IconKey);
        Assert.Equal("GIT", vm.Entries[1].TypeBadge);
        Assert.Equal("IconGitBranch", vm.Entries[1].IconKey);
        Assert.Equal("MD", vm.Entries[2].TypeBadge);
        Assert.Equal("IconFileText", vm.Entries[2].IconKey);

        // Expand subdirectory in-place with child indentation.
        await vm.OpenAsync(vm.Entries[0]);
        Assert.Equal(5, vm.Entries.Count);
        Assert.True(vm.Entries[0].IsExpanded);
        Assert.Equal("IconFolderOpen", vm.Entries[0].IconKey);
        Assert.Equal("App.cs", vm.Entries[1].Name);
        Assert.Equal(1, vm.Entries[1].Depth);
        Assert.Equal(16.0, vm.Entries[1].IndentWidth);
        Assert.Equal("C#", vm.Entries[1].TypeBadge);
        Assert.Equal("DLL", vm.Entries[2].TypeBadge);
        Assert.True(vm.Entries[2].IsBinaryMuted);

        // Live filter narrows tree while keeping parent directory visible.
        vm.SearchQuery = "App.cs";
        Assert.Equal(2, vm.Entries.Count);
        Assert.Equal("src", vm.Entries[0].Name);
        Assert.Equal("App.cs", vm.Entries[1].Name);

        vm.ClearSearchCommand.Execute(null);
        Assert.Equal(5, vm.Entries.Count);

        // Opening a file switches to dedicated full-height viewer; closing returns to preserved tree.
        await vm.OpenAsync(vm.Entries[1]);
        Assert.True(vm.IsViewingFile);
        Assert.False(vm.IsShowingDirectory);
        Assert.Equal("App.cs", vm.SelectedFileName);
        Assert.Equal("C#", vm.SelectedFileTypeBadge);
        Assert.Contains("class App", vm.PreviewText);

        vm.CloseFileViewerCommand.Execute(null);
        Assert.False(vm.IsViewingFile);
        Assert.True(vm.IsShowingDirectory);
        Assert.Equal(5, vm.Entries.Count);
    }

    private sealed class TreeFakeFsService : IFsService
    {
        public event Action<FsChange>? Changed { add { } remove { } }

        public Task<FsListResult> ListAsync(string? path = null, int depth = 1,
            string? workspacePath = null, CancellationToken ct = default)
        {
            var rel = FileTreeViewModel.NormalizeRelative(path);
            if (rel == "src")
            {
                return Task.FromResult(new FsListResult
                {
                    Path = "/workspace/my-app/src",
                    RelativePath = "src",
                    Entries =
                    [
                        new FsEntryDto { Name = "App.cs", Path = "/workspace/my-app/src/App.cs", RelativePath = "src/App.cs", Kind = "file", Size = 128 },
                        new FsEntryDto { Name = "native.dll", Path = "/workspace/my-app/src/native.dll", RelativePath = "src/native.dll", Kind = "file", Size = 5242880 },
                    ],
                });
            }
            return Task.FromResult(new FsListResult
            {
                Path = "/workspace/my-app",
                RelativePath = string.Empty,
                Entries =
                [
                    new FsEntryDto { Name = "README.md", Path = "/workspace/my-app/README.md", RelativePath = "README.md", Kind = "file", Size = 512 },
                    new FsEntryDto { Name = "src", Path = "/workspace/my-app/src", RelativePath = "src", Kind = "directory", Size = 0 },
                    new FsEntryDto { Name = ".gitignore", Path = "/workspace/my-app/.gitignore", RelativePath = ".gitignore", Kind = "file", Size = 64 },
                ],
            });
        }

        public Task<FsReadResult> ReadAsync(string path, long? maxBytes = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new FsReadResult
            {
                Path = "/workspace/my-app/" + path,
                RelativePath = path,
                Content = "public class App {}\n",
                BytesRead = 20,
                TotalBytes = 20,
                MtimeMs = 1,
            });

        public Task<FsWriteResult> WriteAsync(string path, string content, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new FsWriteResult
            {
                Path = "/workspace/my-app/" + path,
                RelativePath = path,
                BytesWritten = content.Length,
                MtimeMs = 2,
            });

        public Task<FsSearchResult> SearchAsync(string query, string mode = "content", string? path = null, int limit = 200,
            bool caseSensitive = false, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new FsSearchResult { Query = query, Mode = mode });

        public Task<FsWatchResult> WatchAsync(string? path = null, bool recursive = true, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new FsWatchResult { WatchId = "w1", Path = "/workspace/my-app", Recursive = recursive });

        public Task UnwatchAsync(string watchId, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    [Fact]
    public void SettingsView_all_SelectedValueBindings_specify_explicit_DataType_for_NativeAOT()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "ZCode.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var xaml = File.ReadAllText(Path.Combine(dir!.FullName, "src", "ZCode.App", "Views", "Shell", "SettingsView.axaml"));
        foreach (System.Text.RegularExpressions.Match match in
                 System.Text.RegularExpressions.Regex.Matches(xaml, @"SelectedValueBinding=""\{Binding ([^}]+)\}"""))
        {
            Assert.Contains("DataType=", match.Groups[1].Value, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PermissionDisplayFormatter_extracts_command_and_localizes_english_options()
    {
        var req = new PermissionRequest(
            "int_bash", "req_bash", PermissionKind.Permission, "s1", "Bash", "high", null,
            [
                new PermissionOption("allow_once", "Allow once", "allow_once"),
                new PermissionOption("allow_project", "Always allow in this project", "allow_always",
                    "Do not ask again for matching requests in this project"),
                new PermissionOption("deny", "Deny", "deny"),
            ],
            null,
            RawPayloadJson: """{"toolName":"Bash","input":{"command":"git status -sb","description":"检查当前仓库改动"}}""");

        var inline = PendingApprovalViewModel.From(req);
        Assert.True(inline.HasDetail);
        Assert.Equal("git status -sb", inline.DetailText);
        Assert.Equal("检查当前仓库改动", inline.Question);
        Assert.Equal("高风险", inline.RiskLabel);
        Assert.Equal(["允许一次", "此项目始终允许", "拒绝"], inline.Options.Select(o => o.Label));

        var dialog = new PermissionDialogViewModel(req);
        Assert.True(dialog.HasDetail);
        Assert.Equal("git status -sb", dialog.DetailText);
        Assert.Equal("此项目中同类请求不再询问", dialog.Options[1].Description);
        Assert.Equal(["允许一次", "此项目始终允许", "拒绝"], dialog.Options.Select(o => o.Label));
    }

    [Fact]
    public void All_xaml_Str_dynamic_resources_exist_with_both_zh_and_en_translations()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "ZCode.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var appDir = Path.Combine(dir!.FullName, "src", "ZCode.App");
        var referencedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(appDir, "*.axaml", SearchOption.AllDirectories))
        {
            var xaml = File.ReadAllText(file);
            foreach (System.Text.RegularExpressions.Match match in
                     System.Text.RegularExpressions.Regex.Matches(xaml, @"\{DynamicResource\s+(Str_[A-Za-z0-9_]+)\}"))
            {
                referencedKeys.Add(match.Groups[1].Value);
            }
        }

        Assert.NotEmpty(referencedKeys);
        foreach (var key in referencedKeys)
        {
            Assert.True(AppStrings.Entries.TryGetValue(key, out var pair), $"Missing i18n key in AppStrings: {key}");
            Assert.False(string.IsNullOrWhiteSpace(pair.Zh), $"Empty zh-CN translation for {key}");
            Assert.False(string.IsNullOrWhiteSpace(pair.En), $"Empty en-US translation for {key}");
        }
    }

    [Fact]
    public void AppStrings_and_WorkbenchLayout_switch_and_persist_ui_language()
    {
        Assert.Equal(AppStrings.ZhCn, AppStrings.ResolveEffective("system", new CultureInfo("zh-CN")));
        Assert.Equal(AppStrings.EnUs, AppStrings.ResolveEffective("system", new CultureInfo("en-US")));

        var tempPath = Path.Combine(Path.GetTempPath(), $"zcode-lang-{Guid.NewGuid():N}.json");
        try
        {
            var layout = new WorkbenchLayoutViewModel(tempPath);
            Assert.Equal(AppStrings.ZhCn, layout.UiLanguage);

            layout.UiLanguage = AppStrings.EnUs;
            Assert.True(layout.IsEnUsLanguage);
            Assert.Equal(AppStrings.EnUs, AppStrings.EffectiveLanguage);
            Assert.Equal("Files", RightDrawerTabItem.TitleFor("files"));
            Assert.Equal("High risk", PermissionDisplayFormatter.LocalizeRiskLevel("high"));
            Assert.Equal("Allow once", PermissionDisplayFormatter.LocalizeOptionLabel("allow_once", "Allow once", "allow_once"));
            Assert.Equal("High", ComposerViewModel.FormatReasoningLevel("high"));
            Assert.Equal("Projects", layout.SidebarModeLabel);
            Assert.Equal("Default", layout.StatusBarStyleLabel);

            var reloaded = new WorkbenchLayoutViewModel(tempPath);
            Assert.Equal(AppStrings.EnUs, reloaded.UiLanguage);

            layout.UiLanguage = AppStrings.ZhCn;
            Assert.Equal(AppStrings.ZhCn, AppStrings.EffectiveLanguage);
            Assert.Equal("文件", RightDrawerTabItem.TitleFor("files"));
            Assert.Equal("高风险", PermissionDisplayFormatter.LocalizeRiskLevel("high"));
        }
        finally
        {
            AppStrings.SetMode(AppStrings.ZhCn);
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public async Task StatusBarViewModel_seeds_historical_rate_ttft_and_tools_from_usage_detail()
    {
        var telemetry = new StubTelemetryService(new UsageDetailResult
        {
            Overview = new UsageOverviewDto
            {
                TotalTokens = 39_900,
                AvgTokPerSec = 46.8,
                AvgTtftMs = 820,
                ToolCalls = 7,
                ToolErrors = 1,
                Turns = 3,
                CostUsd = 0.0110,
                CostCny = 0.0798,
            },
        });
        using var statusBar = new StatusBarViewModel(telemetry, () => "sess_hist");
        await statusBar.LoadAsync();

        Assert.Equal("46.8 tok/s", statusBar.TokenRateLabel);
        Assert.Equal("TTFT 0.8s", statusBar.TtftLabel);
        Assert.Equal("会话 39.9K", statusBar.SessionTokensLabel);
        Assert.Equal("工具 7", statusBar.ToolCallsLabel);
        Assert.True(statusBar.HasToolErrors);
    }

    [Fact]
    public void Metrics_strip_lives_under_composer_and_not_duplicated_at_window_bottom()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "ZCode.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var root = dir!.FullName;
        var composer = File.ReadAllText(Path.Combine(root, "src", "ZCode.App", "Views", "Shell", "ComposerView.axaml"));
        var mainWindow = File.ReadAllText(Path.Combine(root, "src", "ZCode.App", "Views", "MainWindow.axaml"));

        Assert.Contains("x:Name=\"ComposerMetricsStrip\"", composer, StringComparison.Ordinal);
        Assert.DoesNotContain("<shell:StatusBarView", mainWindow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Opening_files_creates_dedicated_drawer_tabs_and_renders_markdown_by_default()
    {
        var fs = new TreeFakeFsService();
        using var files = new FileTreeViewModel(fs, () => "/workspace/my-app");
        OpenFileTabViewModel? opened = null;
        files.FileTabOpened += tab => opened = tab;

        await files.LoadAsync();
        Assert.Empty(files.OpenFileTabs);

        // Markdown file opens in its own tab and defaults to rendered Markdown preview.
        await files.OpenFileAsync("README.md");
        Assert.Single(files.OpenFileTabs);
        Assert.NotNull(opened);
        Assert.Equal("file:README.md", opened!.TabKey);
        Assert.True(opened.IsMarkdownFile);
        Assert.True(opened.CanPreviewMarkdown);
        Assert.True(opened.ShowMarkdownPreview);
        Assert.False(opened.ShowCodeEditor);
        Assert.False(opened.ShowSaveButton);

        // Switching to Source mode reveals editor + Save button; editing marks dirty without breaking preview toggle.
        opened.SwitchToSourceCommand.Execute(null);
        Assert.False(opened.ShowMarkdownPreview);
        Assert.True(opened.ShowCodeEditor);
        Assert.True(opened.ShowSaveButton);

        opened.Content = "# Updated heading\n\nBody";
        Assert.True(opened.IsDirty);
        opened.SwitchToPreviewCommand.Execute(null);
        Assert.True(opened.ShowMarkdownPreview);
        Assert.True(opened.ShowSaveButton); // stays visible while dirty

        // Opening a non-Markdown code file adds a second independent tab in code editor mode.
        await files.OpenFileAsync("src/App.cs");
        Assert.Equal(2, files.OpenFileTabs.Count);
        var csTab = files.ActiveFileTab;
        Assert.NotNull(csTab);
        Assert.Equal("file:src/App.cs", csTab!.TabKey);
        Assert.False(csTab.IsMarkdownFile);
        Assert.False(csTab.CanPreviewMarkdown);
        Assert.False(csTab.ShowMarkdownPreview);
        Assert.True(csTab.ShowCodeEditor);

        // Re-opening dirty README.md focuses it WITHOUT clobbering unsaved edits.
        await files.OpenFileAsync("README.md");
        Assert.Same(opened, files.ActiveFileTab);
        Assert.Equal("# Updated heading\n\nBody", opened.Content);
        Assert.True(opened.IsDirty);

        // Tab pill helper preserves filenames across language refreshes.
        var mdPill = new RightDrawerTabItem(opened.TabKey, RightDrawerTabItem.TitleFor(opened.TabKey), isActive: true);
        Assert.True(mdPill.IsFileTab);
        Assert.Equal("README.md", mdPill.Title);
        Assert.Equal("README.md", mdPill.FileRelativePath);
        Assert.Equal("IconFileText", mdPill.FileIconKey);
        mdPill.RefreshLocalizedTitle();
        Assert.Equal("README.md", mdPill.Title);

        // Closing the active tab falls back cleanly to the remaining open file tab.
        files.CloseFileTab("README.md");
        Assert.Single(files.OpenFileTabs);
        Assert.Same(csTab, files.ActiveFileTab);
    }

    [Fact]
    public void RightDrawerView_hosts_markdown_renderer_and_dedicated_file_tab_viewer()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "ZCode.App")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var drawer = File.ReadAllText(Path.Combine(dir!.FullName, "src", "ZCode.App", "Views", "Shell", "RightDrawerView.axaml"));

        Assert.Contains("IsFileViewerPanelVisible", drawer, StringComparison.Ordinal);
        Assert.Contains("<controls:MarkdownHost Markdown=\"{Binding Content}\"/>", drawer, StringComparison.Ordinal);
        Assert.Contains("SwitchToPreviewCommand", drawer, StringComparison.Ordinal);
        Assert.Contains("SwitchToSourceCommand", drawer, StringComparison.Ordinal);
    }

    private sealed class StubTelemetryService(UsageDetailResult detail) : ITelemetryService
    {
        public event Action<TurnMetricsDto>? TurnMetricsReceived { add { } remove { } }
        public Task<SessionTurnMetricsResult> GetTurnMetricsAsync(string? sessionId = null, string? turnId = null, CancellationToken ct = default) =>
            Task.FromResult(new SessionTurnMetricsResult { SessionId = sessionId });
        public Task<UsageDetailResult> GetUsageDetailAsync(UsageDetailParams parameters, CancellationToken ct = default) =>
            Task.FromResult(detail);
        public Task<UsageExportResult> ExportUsageAsync(UsageExportParams parameters, CancellationToken ct = default) =>
            Task.FromResult(new UsageExportResult());
        public void Dispose() { }
    }
}
