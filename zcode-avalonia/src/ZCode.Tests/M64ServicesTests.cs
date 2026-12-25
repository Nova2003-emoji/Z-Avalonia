using System.Text.Json;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// M6.4 coverage: workflows/memory/diagnostics/editor view models, session goal and input
/// prediction against service doubles (no hostd, no filesystem).
/// </summary>
public sealed class M64ServicesTests
{
    private static JsonElement Json(string text) =>
        JsonDocument.Parse(text).RootElement.Clone();

    // ── workflows ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Workflows_list_runs_and_policy_are_projected()
    {
        var fake = new FakeWorkflowsService
        {
            List = Json("""
                {"workflows":[{"name":"deploy","description":"ship it","scope":"project","path":"/w/deploy.js"}],
                 "invalid":[],"dir":"/w"}
                """),
            Runs = Json("""{"runs":[{"runId":"r1","name":"deploy","status":"completed","updatedAt":5,"artifacts":[{},{}]}]}"""),
        };
        var vm = new WorkflowsViewModel(fake, () => "/ws");
        await vm.LoadAsync();
        Assert.Single(vm.Workflows);
        Assert.Equal("deploy", vm.Workflows[0].Name);
        Assert.Contains("ship it", vm.Workflows[0].Label, StringComparison.Ordinal);

        vm.SelectedWorkflow = vm.Workflows[0];
        await vm.LoadRunsAsync();
        Assert.Single(vm.Runs);
        Assert.Equal(2, vm.Runs[0].ArtifactCount);
        Assert.Equal("r1", fake.LastRunsName is null ? vm.Runs[0].RunId : vm.Runs[0].RunId);

        vm.PolicyEnabled = true;
        vm.PolicyMode = "alwaysOn";
        await vm.SavePolicyAsync();
        Assert.True(fake.LastPolicyEnabled);
        Assert.Contains("已启用", vm.PolicyStatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Workflows_session_runs_use_the_current_session()
    {
        var fake = new FakeWorkflowsService { SessionRuns = Json("""{"runs":[{"runId":"s-run"}]}""") };
        var vm = new WorkflowsViewModel(fake, () => "/ws");
        await vm.LoadSessionRunsAsync("sess_1");
        Assert.Equal("sess_1", fake.LastSessionId);
        Assert.Single(vm.Runs);
        Assert.Equal("s-run", vm.Runs[0].RunId);
    }

    // ── memory ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Memory_save_read_delete_and_clear_update_the_list()
    {
        var fake = new FakeMemoryService();
        var vm = new MemoryViewModel(fake, () => "/ws")
        {
            Scope = "global",
            Name = "notes",
            Content = "hello",
        };
        await vm.SaveAsync();
        Assert.Equal("notes.md", fake.SavedName);
        Assert.Single(vm.Memories);
        Assert.Contains("已保存", vm.StatusText, StringComparison.Ordinal);

        await vm.ReadAsync("global", "notes");
        Assert.Equal("hello", vm.Content);

        vm.SelectedMemory = vm.Memories[0];
        await vm.DeleteSelectedAsync();
        Assert.Empty(vm.Memories);

        await vm.ClearAsync();
        Assert.Equal(1, fake.ClearCalls);
    }

    // ── goal + input prediction ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Goal_set_and_clear_project_the_agent_response()
    {
        var fake = new FakeGoalService();
        var vm = new SessionGoalViewModel(fake, () => "sess_1", () => "/ws");
        await vm.RefreshAsync();
        Assert.False(vm.HasGoal);

        Assert.True(await vm.SetObjectiveAsync("ship M6.4"));
        Assert.True(vm.HasGoal);
        Assert.Equal("Goal active", vm.GoalText);

        await vm.ClearAsync();
        Assert.False(vm.HasGoal);
        Assert.Equal("Goal cleared.", fake.LastResponse);
    }

    [Fact]
    public async Task Composer_prediction_uses_the_top_candidate_and_accepts_it()
    {
        var goal = new FakeGoalService();
        var composer = new ComposerViewModel(() => "sess_1", () => "/ws", goal)
        {
            Text = "run ",
        };
        var result = await composer.RequestPredictionAsync();
        Assert.NotNull(result);
        Assert.Equal("the tests", composer.PredictionText);
        Assert.True(composer.HasPrediction);
        Assert.Contains("suggest", composer.PredictionStatus, StringComparison.Ordinal);

        Assert.True(composer.AcceptPrediction());
        Assert.Equal("run the tests", composer.Text);
        Assert.False(composer.HasPrediction);
    }

    [Fact]
    public async Task Composer_prediction_without_a_session_is_unavailable()
    {
        var composer = new ComposerViewModel(null, null, new FakeGoalService());
        Assert.Null(await composer.RequestPredictionAsync());
        Assert.Contains("不可用", composer.PredictionStatus, StringComparison.Ordinal);
    }

    // ── diagnostics + editors ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Diagnostics_lists_reads_and_exports()
    {
        var fake = new FakeDiagnosticsService();
        var vm = new DiagnosticsViewModel(fake);
        await vm.LoadAsync();
        Assert.Single(vm.Crashes);
        vm.SelectedCrash = vm.Crashes[0];
        await vm.ReadSelectedAsync();
        Assert.Contains("boom", vm.ReportText, StringComparison.Ordinal);

        await vm.ExportAsync();
        Assert.EndsWith("diagnostics-1.json", vm.ExportPath, StringComparison.Ordinal);
        Assert.Contains("已脱敏", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task System_editors_detect_and_report_launch_errors()
    {
        var fake = new FakeSystemEditorsService();
        var vm = new SystemEditorsViewModel(fake);
        await vm.DetectAsync();
        Assert.Single(vm.Editors);
        Assert.Equal("linux", vm.Platform);

        vm.SelectedEditor = vm.Editors[0];
        vm.TargetPath = "/tmp/file.txt";
        fake.LaunchError = "system: path does not exist";
        await vm.OpenInEditorAsync();
        Assert.Contains("打开失败", vm.StatusText, StringComparison.Ordinal);
    }

    // ── fakes ───────────────────────────────────────────────────────────────────────────────

    private sealed class FakeWorkflowsService : IWorkflowsService
    {
        public JsonElement List { get; set; } = Json("""{"workflows":[],"invalid":[],"dir":"/w"}""");
        public JsonElement Runs { get; set; } = Json("""{"runs":[]}""");
        public JsonElement SessionRuns { get; set; } = Json("""{"runs":[]}""");
        public string? LastRunsName { get; private set; }
        public string? LastSessionId { get; private set; }
        public bool LastPolicyEnabled { get; private set; }

        public Task<JsonElement> ListAsync(string? workspacePath = null, string? scope = null,
            CancellationToken ct = default) => Task.FromResult(List);

        public Task<WorkflowGetResult> GetAsync(string name, string? scope = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new WorkflowGetResult { Ok = false, Reason = "not_found" });

        public Task<WorkflowSaveResult> SaveAsync(string runId, string name, WorkflowMetaDto meta,
            string? scope = null, bool? overwrite = null, string? workspacePath = null,
            CancellationToken ct = default) => Task.FromResult(new WorkflowSaveResult { Ok = true });

        public Task<WorkflowMutationResult> DeleteAsync(string name, string? scope = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new WorkflowMutationResult { Ok = true });

        public Task<WorkflowMutationResult> MoveAsync(string name, string? workspacePath = null,
            CancellationToken ct = default) => Task.FromResult(new WorkflowMutationResult { Ok = true });

        public Task<WorkflowMutationResult> UpdateMetaAsync(string name, WorkflowMetaDto meta,
            string? scope = null, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new WorkflowMutationResult { Ok = true });

        public Task<JsonElement> RunsAsync(string? name = null, string? scope = null, int? limit = null,
            string? workspacePath = null, CancellationToken ct = default)
        {
            LastRunsName = name;
            return Task.FromResult(Runs);
        }

        public Task<JsonElement> ForRunAsync(string runId,
            IReadOnlyList<WorkflowCandidateDto>? candidates = null, string? workspacePath = null,
            CancellationToken ct = default) => Task.FromResult(Json("{}"));

        public Task<JsonElement> SessionRunsAsync(string sessionId, int? limit = null,
            string? workspacePath = null, CancellationToken ct = default)
        {
            LastSessionId = sessionId;
            return Task.FromResult(SessionRuns);
        }

        public Task<JsonElement> SessionRunEventsAsync(string sessionId, string runId,
            long? afterSequence = null, int? limit = null, string? workspacePath = null,
            CancellationToken ct = default) => Task.FromResult(Json("""{"events":[]}"""));

        public Task<JsonElement> SessionRunArtifactsAsync(string sessionId, string runId,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(Json("""{"artifacts":[]}"""));

        public Task<JsonElement> SessionRunArtifactReadAsync(string sessionId, string runId,
            string? artifactId = null, int? version = null, string? workspacePath = null,
            CancellationToken ct = default) => Task.FromResult(Json("{}"));

        public Task<JsonElement> SessionRunNodeResultAsync(string sessionId, string runId,
            string? nodeId = null, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(Json("{}"));

        public Task<DynamicWorkflowPolicyResult> UpdatePolicyAsync(bool enabled, string? mode = null,
            string? workspacePath = null, CancellationToken ct = default)
        {
            LastPolicyEnabled = enabled;
            return Task.FromResult(new DynamicWorkflowPolicyResult { Enabled = enabled, Mode = mode });
        }

        public Task<WorkspacePreferencesResult> UpdatePreferencesAsync(
            WorkspacePreferencesParams preferences, CancellationToken ct = default) =>
            Task.FromResult(new WorkspacePreferencesResult());
    }

    private sealed class FakeMemoryService : IMemoryService
    {
        private readonly List<MemoryItemDto> _items = [];
        public string? SavedName { get; private set; }
        public int ClearCalls { get; private set; }

        public Task<MemoryListResult> ListAsync(string? scope = null, string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new MemoryListResult { Memories = _items.ToArray() });

        public Task<MemoryReadResult> ReadAsync(string scope, string name,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new MemoryReadResult { Scope = scope, Name = name, Content = "hello" });

        public Task<MemorySaveResult> SaveAsync(string scope, string name, string content,
            string? workspacePath = null, CancellationToken ct = default)
        {
            SavedName = name + ".md";
            var item = new MemoryItemDto
            {
                Scope = scope,
                Name = SavedName,
                SizeBytes = content.Length,
                Preview = content,
            };
            _items.RemoveAll(existing => existing.Name == item.Name);
            _items.Add(item);
            return Task.FromResult(new MemorySaveResult { Saved = true, Memory = item });
        }

        public Task<MemoryDeleteResult> DeleteAsync(string scope, string name,
            string? workspacePath = null, CancellationToken ct = default)
        {
            _items.RemoveAll(item => item.Name == name);
            return Task.FromResult(new MemoryDeleteResult { Deleted = true, Scope = scope, Name = name });
        }

        public Task<MemoryClearResult> ClearAsync(string scope, string? workspacePath = null,
            CancellationToken ct = default)
        {
            ClearCalls++;
            var count = _items.Count;
            _items.Clear();
            return Task.FromResult(new MemoryClearResult { Cleared = count, Scope = scope });
        }
    }

    private sealed class FakeGoalService : ISessionGoalService
    {
        public string? LastResponse { get; private set; }

        public Task<SessionGoalResult> ShowAsync(string sessionId, string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new SessionGoalResult { Response = "No goal is active." });

        public Task<SessionGoalResult> SetAsync(string sessionId, string objective,
            bool replace = false, string? workspacePath = null, CancellationToken ct = default)
        {
            LastResponse = "Goal active";
            return Task.FromResult(new SessionGoalResult { Response = LastResponse, StartedTurn = true });
        }

        public Task<SessionGoalResult> PauseAsync(string sessionId, string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new SessionGoalResult { Response = "Goal paused." });

        public Task<SessionGoalResult> ResumeAsync(string sessionId, string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new SessionGoalResult { Response = "Goal resumed." });

        public Task<SessionGoalResult> ClearAsync(string sessionId, string? workspacePath = null,
            CancellationToken ct = default)
        {
            LastResponse = "Goal cleared.";
            return Task.FromResult(new SessionGoalResult { Response = LastResponse });
        }

        public Task<InputPredictionResult> PredictAsync(string sessionId, long revision,
            string? draft, string? requestId = null, string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new InputPredictionResult
            {
                Decision = "suggest",
                TopConfidence = 0.9,
                Candidates =
                [
                    new InputPredictionCandidateDto { Text = "the tests", Confidence = 0.9 },
                    new InputPredictionCandidateDto { Text = "the build", Confidence = 0.4 },
                ],
            });
    }

    private sealed class FakeDiagnosticsService : IDiagnosticsService
    {
        public Task<DiagnosticsCrashesResult> ListCrashesAsync(CancellationToken ct = default) =>
            Task.FromResult(new DiagnosticsCrashesResult
            {
                Directory = "/home/.zcode/gui-crashes",
                Crashes =
                [
                    new CrashEntryDto { File = "crash-1.json", Kind = "panic", Message = "boom" },
                ],
            });

        public Task<DiagnosticsCrashReadResult> ReadCrashAsync(string file,
            CancellationToken ct = default) =>
            Task.FromResult(new DiagnosticsCrashReadResult
            {
                File = file,
                Report = Json("""{"kind":"panic","message":"boom"}"""),
            });

        public Task<DiagnosticsExportResult> ExportAsync(CancellationToken ct = default) =>
            Task.FromResult(new DiagnosticsExportResult
            {
                Path = "/home/.zcode/diagnostics/diagnostics-1.json",
                File = "diagnostics-1.json",
                Bytes = 128,
            });
    }

    private sealed class FakeSystemEditorsService : ISystemEditorsService
    {
        public string? LaunchError { get; set; }

        public Task<SystemEditorsResult> ListEditorsAsync(CancellationToken ct = default) =>
            Task.FromResult(new SystemEditorsResult
            {
                Platform = "linux",
                Editors = [new SystemEditorDto { Id = "vscode", Label = "VS Code", Available = true }],
            });

        public Task<SystemOpenResult> OpenInEditorAsync(string editor, string path,
            CancellationToken ct = default) => LaunchError is null
            ? Task.FromResult(new SystemOpenResult { Opened = true, Editor = editor, Path = path })
            : Task.FromException<SystemOpenResult>(new InvalidOperationException(LaunchError));

        public Task<SystemOpenResult> OpenInFileManagerAsync(string path,
            CancellationToken ct = default) =>
            Task.FromResult(new SystemOpenResult { Opened = true, Path = path, Kind = "file-manager" });
    }
}
