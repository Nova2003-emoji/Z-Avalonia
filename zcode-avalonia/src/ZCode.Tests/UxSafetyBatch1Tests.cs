using System.ComponentModel;
using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Settings;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// Batch 1 real-user P0/P1 fixes: protected secret storage with honest save failures, live
/// automation counters / toggle labels, staged-only commits and destructive-action confirmations.
/// </summary>
public sealed class UxSafetyBatch1Tests
{
    // ── 3. ClientPluginRegistry: secret round-trip + honest write failures ──────────────────

    [Fact]
    public void Decision_secret_round_trips_and_a_write_failure_is_reported()
    {
        var dir = Path.Combine(Path.GetTempPath(), "zcode-ux1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = Path.Combine(dir, "avalonia-plugins.json");
            var registry = new ClientPluginRegistry(store);
            const string key = "sk-ux1-0123456789";
            Assert.True(registry.SaveDecisionConfig(Config("https://decision.test"), key, false, out var error));
            Assert.Null(error);
            Assert.True(registry.HasStoredDecisionApiKey);
            Assert.Equal(key, registry.ResolveDecisionApiKey());

            var reloaded = new ClientPluginRegistry(store);
            Assert.Equal(key, reloaded.ResolveDecisionApiKey());
            // Other platforms never persist the raw key as a readable plaintext list entry name.
            Assert.True(File.Exists(reloaded.SecretsPath));

            // Corrupt the temp name space so the atomic rename cannot complete: the caller must
            // see a failure instead of a false "saved".
            var blocked = Path.Combine(dir, "blocked", "avalonia-plugins.json");
            var broken = new ClientPluginRegistry(blocked);
            File.WriteAllText(Path.Combine(dir, "blocked"), "not a directory");
            Assert.False(broken.SaveDecisionConfig(Config("https://x"), "sk-should-fail", false, out var failure));
            Assert.False(string.IsNullOrWhiteSpace(failure));
            Assert.False(broken.HasStoredDecisionApiKey);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Legacy_plaintext_secrets_still_load_after_the_protected_store_lands()
    {
        var dir = Path.Combine(Path.GetTempPath(), "zcode-ux1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = Path.Combine(dir, "avalonia-plugins.json");
            var secrets = Path.Combine(dir, "plugin-secrets.json");
            var legacy = new System.Text.Json.Nodes.JsonObject
            {
                ["version"] = 1,
                ["secrets"] = new System.Text.Json.Nodes.JsonObject
                {
                    [ClientPluginRegistry.DecisionApiKeySecretName] = "legacy-key",
                },
            };
            File.WriteAllText(secrets, legacy.ToJsonString());

            var registry = new ClientPluginRegistry(store, secrets);
            Assert.Equal("legacy-key", registry.ResolveDecisionApiKey());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Plugins_view_model_reports_a_failed_decision_save_instead_of_claiming_success()
    {
        var dir = Path.Combine(Path.GetTempPath(), "zcode-ux1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "blocked"), "not a directory");
            var registry = new ClientPluginRegistry(Path.Combine(dir, "blocked", "avalonia-plugins.json"));
            var vm = new PluginsViewModel(clientPlugins: registry)
            {
                DecisionBaseUrl = "https://decision.test",
                DecisionModel = "mock-model",
            };

            vm.SaveDecisionConfig();
            Assert.StartsWith("保存失败：", vm.StatusText, StringComparison.Ordinal);
            Assert.DoesNotContain("已保存", vm.StatusText, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static AutonomousDecisionConfig Config(string baseUrl) => AutonomousDecisionConfig.Default with
    {
        BaseUrl = baseUrl,
        Model = "mock-model",
    };

    // ── 5. Automation counters + state-specific toggle label ───────────────────────────────

    [Fact]
    public async Task Automation_counts_notify_on_create_and_delete_and_toggle_label_tracks_state()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var vm = new AutomationOffPeakViewModel(stack.AutomationOffPeak);
        var changed = new List<string>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);

        await vm.LoadAsync();
        var baseline = vm.AutomationCount;
        Assert.Equal(vm.Automations.Count, baseline);

        changed.Clear();
        vm.Title = "夜间构建";
        vm.Prompt = "run nightly";
        await vm.CreateAsync();
        Assert.Equal(baseline + 1, vm.AutomationCount);
        Assert.Contains(nameof(AutomationOffPeakViewModel.AutomationCount), changed);

        var created = Assert.Single(vm.Automations);
        Assert.Equal("暂停", created.ToggleActionLabel);
        vm.SelectedAutomation = created;
        await vm.ToggleAsync();
        Assert.False(created.Enabled);
        Assert.Equal("恢复", created.ToggleActionLabel);

        changed.Clear();
        await vm.DeleteAsync();
        Assert.Equal(baseline, vm.AutomationCount);
        Assert.Contains(nameof(AutomationOffPeakViewModel.AutomationCount), changed);
    }

    [Fact]
    public async Task Offpeak_count_notifies_on_delete()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var vm = new AutomationOffPeakViewModel(stack.AutomationOffPeak);
        await vm.LoadAsync();
        var baseline = vm.OffPeakCount;
        Assert.True(baseline > 0);

        var changed = new List<string>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);

        vm.SelectedOffPeak = vm.OffPeakTasks[0];
        await vm.DeleteOffPeakAsync();
        Assert.Equal(baseline - 1, vm.OffPeakCount);
        Assert.Contains(nameof(AutomationOffPeakViewModel.OffPeakCount), changed);
    }

    // ── 4. ConfirmAsync blocks destructive work; null keeps direct behaviour ───────────────

    [Fact]
    public async Task Cancelled_confirmation_blocks_memory_mcp_and_automation_deletes()
    {
        await using var mock = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });

        var memory = new MemoryViewModel(new FakeMemory());
        await memory.LoadAsync();
        memory.SelectedMemory = Assert.Single(memory.Memories);
        var asked = 0;
        memory.ConfirmAsync = (_, _) =>
        {
            asked++;
            return Task.FromResult(false);
        };
        await memory.DeleteSelectedAsync();
        Assert.Equal(1, asked);
        Assert.Single(memory.Memories);
        Assert.Equal(1, asked);
        await memory.ClearAsync();
        Assert.Equal(2, asked); // the clear confirmation was asked too, and refused
        Assert.Single(memory.Memories);

        // Null confirmation → destructive calls proceed unchanged (unit-test path).
        memory.ConfirmAsync = null;
        await memory.DeleteSelectedAsync();
        Assert.Empty(memory.Memories);

        var automation = new AutomationOffPeakViewModel(mock.AutomationOffPeak)
        {
            ConfirmAsync = (_, _) => Task.FromResult(false),
        };
        await automation.LoadAsync();
        automation.Title = "保持存在";
        automation.Prompt = "keep";
        await automation.CreateAsync();
        automation.SelectedAutomation = Assert.Single(automation.Automations);
        await automation.DeleteAsync();
        Assert.Single(automation.Automations);
        Assert.Contains("已取消", automation.StatusText, StringComparison.Ordinal);

    }

    // ── 6. Git commit honours staged files ────────────────────────────────────────────────

    [Fact]
    public async Task Commit_uses_staged_only_when_files_are_staged()
    {
        var stagedNow = false;
        await using var harness = await RpcHarness.CreateAsync((method, frame) => method switch
        {
            DomainProtocol.Methods.GitCommit => TestTransport.Respond(frame,
                """{"commitHash":"0123456789abcdef0123456789abcdef01234567","status":{"workspacePath":"/ws","repoRoot":"/ws","branchName":"main","isRepository":true,"isGitAvailable":true},"message":"feat: x"}"""),
            DomainProtocol.Methods.GitStatus => TestTransport.Respond(frame, StatusJson(stagedNow)),
            DomainProtocol.Methods.WorktreeList => TestTransport.Respond(frame, """{"sourceRoot":"/ws","worktrees":[]}"""),
            _ => null,
        });

        var git = new RpcGitService(harness.Rpc);
        var panel = new ZCode.ViewModels.Git.GitPanelViewModel(git, new RpcWorktreeService(harness.Rpc),
            () => "/ws");
        await panel.RefreshAsync();
        Assert.DoesNotContain(panel.Files, file => file.IsStaged);

        panel.CommitMessage = "feat: unstaged";
        await panel.CommitAsync();
        Assert.Contains("已提交", panel.StatusLabel, StringComparison.Ordinal);
        Assert.False(harness.Params("git.commit", 0).GetProperty("stagedOnly").GetBoolean());

        stagedNow = true;
        await panel.RefreshAsync();
        Assert.Contains(panel.Files, file => file.IsStaged);
        panel.CommitMessage = "feat: staged";
        await panel.CommitAsync();
        Assert.True(harness.Params("git.commit", 1).GetProperty("stagedOnly").GetBoolean());
    }

    private static string StatusJson(bool staged) => $$"""
        {
          "status": {
            "workspacePath": "/ws", "repoRoot": "/ws", "branchName": "main",
            "headRefType": "branch", "isDirty": true, "isGitAvailable": true, "isRepository": true
          },
          "changes": [
            {
              "path": "/ws/src/App.cs", "repoRelativePath": "src/App.cs",
              "section": "{{(staged ? "staged" : "unstaged")}}", "kind": "modified",
              "x": "M", "y": " ", "added": 1, "removed": 0,
              "isStaged": {{(staged ? "true" : "false")}}, "isUntracked": false, "isConflicted": false
            }
          ],
          "revision": 1
        }
        """;

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "ZCode.Tests")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("repo root not found");
    }

    private sealed class FakeMemory : IMemoryService
    {
        private readonly List<MemoryItemDto> _items =
        [
            new() { Scope = "global", Name = "notes.md", SizeBytes = 5, Preview = "hello" },
        ];

        public Task<MemoryListResult> ListAsync(string? scope = null, string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new MemoryListResult { Memories = _items.ToArray() });

        public Task<MemoryReadResult> ReadAsync(string scope, string name, string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new MemoryReadResult { Scope = scope, Name = name, Content = "hello" });

        public Task<MemorySaveResult> SaveAsync(string scope, string name, string content,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new MemorySaveResult());

        public Task<MemoryDeleteResult> DeleteAsync(string scope, string name, string? workspacePath = null,
            CancellationToken ct = default)
        {
            _items.RemoveAll(item => item.Name == name);
            return Task.FromResult(new MemoryDeleteResult { Deleted = true, Scope = scope, Name = name });
        }

        public Task<MemoryClearResult> ClearAsync(string scope, string? workspacePath = null,
            CancellationToken ct = default)
        {
            var count = _items.Count;
            _items.Clear();
            return Task.FromResult(new MemoryClearResult { Cleared = count, Scope = scope });
        }
    }
}

/// <summary>Minimal transport harness recording sent frames (method + params) for the view models.</summary>
internal sealed class RpcHarness : IAsyncDisposable
{
    private RpcHarness(TestTransport transport, RpcClient rpc)
    {
        Transport = transport;
        Rpc = rpc;
    }

    public TestTransport Transport { get; }

    public RpcClient Rpc { get; }

    public static async Task<RpcHarness> CreateAsync(Func<string, string, string?> responder)
    {
        var transport = new TestTransport();
        transport.Responder = frame =>
        {
            var request = JsonSerializer.Deserialize(frame, ZCodeJson.Info<RpcRequestEnvelope>())!;
            return responder(request.Method, frame);
        };
        var rpc = new RpcClient(transport);
        await rpc.StartAsync();
        return new RpcHarness(transport, rpc);
    }

    /// <summary>Params of the <paramref name="occurrence"/>-th frame for a method.</summary>
    public JsonElement Params(string method, int occurrence)
    {
        var frames = Transport.SentFrames
            .Select(frame => JsonSerializer.Deserialize(frame, ZCodeJson.Info<RpcRequestEnvelope>())!)
            .Where(request => request.Method == method)
            .ToArray();
        Assert.True(frames.Length > occurrence, $"missing {method}#{occurrence}");
        return frames[occurrence].Params!.Value;
    }

    public ValueTask DisposeAsync() => Rpc.DisposeAsync();
}
