using System.Text.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Git;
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
}
