using System.Text.Json;
using Xunit;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Settings;

namespace ZCode.Tests;

/// <summary>
/// Hand-feel batch 2: customizable persisted shortcuts, the MCP structured quick-form (with
/// non-destructive extra-field preservation), localized automation run lines and the friendly
/// model dropdowns for Automation / Subagents.
/// </summary>
public sealed class HandFeelBatch2Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), "zcode-batch2-" + Guid.NewGuid().ToString("N"));

    private string TempFile(string name)
    {
        Directory.CreateDirectory(_tempDir);
        return Path.Combine(_tempDir, name);
    }

    // ── Shortcuts ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Shortcuts_default_to_eight_bindings_with_canonical_gestures()
    {
        var vm = new ShortcutsViewModel(TempFile("shortcuts.json"));

        Assert.Equal(9, vm.Items.Count);
        Assert.Equal("Ctrl+K", vm.GetGesture(ShortcutActionIds.CommandPalette));
        Assert.Equal("Ctrl+B", vm.GetGesture(ShortcutActionIds.ToggleSidebar));
        Assert.Equal("Ctrl+Alt+B", vm.GetGesture(ShortcutActionIds.ToggleRightDrawer));
        Assert.Equal("Ctrl+J", vm.GetGesture(ShortcutActionIds.ToggleTerminal));
        Assert.Equal("Ctrl+,", vm.GetGesture(ShortcutActionIds.OpenSettings));
        Assert.Equal("Ctrl+N", vm.GetGesture(ShortcutActionIds.NewSession));
        Assert.Equal("Ctrl+Shift+L", vm.GetGesture(ShortcutActionIds.ToggleTheme));
        Assert.Equal("Ctrl+O", vm.GetGesture(ShortcutActionIds.OpenWorkspace));
        Assert.Equal("Ctrl+F", vm.GetGesture(ShortcutActionIds.SearchTranscript));
        Assert.All(vm.Items, row => Assert.Equal(row.Description.Length > 0, row.Label.Length > 0));
        Assert.Contains("命令面板", vm.Items[0].Description, StringComparison.Ordinal);
    }

    [Fact]
    public void Shortcuts_custom_binding_persists_atomically_and_reloads()
    {
        var path = TempFile("shortcuts.json");
        var vm = new ShortcutsViewModel(path);

        var palette = vm.Items.Single(row => row.ActionId == ShortcutActionIds.CommandPalette);
        vm.StartRecording(palette);
        Assert.True(vm.IsRecording);
        Assert.Equal("按下快捷键…", palette.KeycapLabel);
        Assert.True(vm.HandleCapturedGesture("Ctrl+Shift+P"));

        Assert.False(vm.IsRecording);
        Assert.Equal("Ctrl+Shift+P", vm.GetGesture(ShortcutActionIds.CommandPalette));
        Assert.True(palette.IsCustomized);
        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp", SearchOption.AllDirectories));

        var reloaded = new ShortcutsViewModel(path);
        Assert.Equal("Ctrl+Shift+P", reloaded.GetGesture(ShortcutActionIds.CommandPalette));
        Assert.Equal("Ctrl+B", reloaded.GetGesture(ShortcutActionIds.ToggleSidebar));
    }

    [Fact]
    public void Shortcuts_reject_bare_letters_and_require_modifiers_or_function_keys()
    {
        var vm = new ShortcutsViewModel(TempFile("shortcuts.json"));
        Assert.Null(ShortcutsViewModel.NormalizeGesture(ctrl: false, shift: false, alt: false, meta: false, "A"));
        Assert.Equal("F5", ShortcutsViewModel.NormalizeGesture(false, false, false, false, "F5"));
        Assert.Equal("Ctrl+K", ShortcutsViewModel.NormalizeGestureString("control + k"));
        Assert.Equal("Ctrl+Alt+Shift+Meta+B", ShortcutsViewModel.NormalizeGestureString("meta+Shift+alt+ctrl+b"));

        var row = vm.Items.Single(r => r.ActionId == ShortcutActionIds.NewSession);
        vm.StartRecording(row);
        Assert.False(vm.HandleCapturedGesture("A"));
        Assert.Equal("Ctrl+N", vm.GetGesture(ShortcutActionIds.NewSession));
        Assert.Contains("不能用作快捷键", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void Shortcuts_refuse_conflicts_with_a_clear_chinese_status()
    {
        var vm = new ShortcutsViewModel(TempFile("shortcuts.json"));
        var terminal = vm.Items.Single(r => r.ActionId == ShortcutActionIds.ToggleTerminal);

        vm.StartRecording(terminal);
        Assert.False(vm.HandleCapturedGesture("Ctrl+B"));
        Assert.True(vm.IsRecording); // stays recording so the user can retry
        Assert.Equal("快捷键 Ctrl+B 已被「显示 / 隐藏左侧栏」占用", vm.StatusText);
        Assert.Equal("Ctrl+J", vm.GetGesture(ShortcutActionIds.ToggleTerminal));

        Assert.True(vm.HandleCapturedGesture("Ctrl+Alt+J"));
        Assert.Equal("Ctrl+Alt+J", vm.GetGesture(ShortcutActionIds.ToggleTerminal));
    }

    [Fact]
    public void Shortcuts_esc_cancel_and_single_row_and_reset_all_restore_defaults()
    {
        var path = TempFile("shortcuts.json");
        var vm = new ShortcutsViewModel(path);
        Assert.True(vm.TrySetGesture(ShortcutActionIds.ToggleTerminal, "Ctrl+Alt+T"));

        var terminal = vm.Items.Single(r => r.ActionId == ShortcutActionIds.ToggleTerminal);
        Assert.True(terminal.IsCustomized);
        vm.ResetShortcut(terminal);
        Assert.False(terminal.IsCustomized);
        Assert.Equal("Ctrl+J", terminal.DisplayGesture);

        vm.TrySetGesture(ShortcutActionIds.ToggleTerminal, "Ctrl+Alt+T");
        vm.TrySetGesture(ShortcutActionIds.CommandPalette, "Ctrl+Alt+K");
        vm.ResetAll();
        Assert.All(vm.Items, row => Assert.False(row.IsCustomized));
        Assert.DoesNotContain(new ShortcutsViewModel(path).Items, r => r.IsCustomized);

        vm.StartRecording(vm.Items[0]);
        vm.CancelRecording();
        Assert.False(vm.IsRecording);
        Assert.Null(vm.RecordingActionId);
    }

    [Fact]
    public void Shortcuts_TryResolveAction_matches_canonical_gestures_only()
    {
        var vm = new ShortcutsViewModel(TempFile("shortcuts.json"));

        Assert.True(vm.TryResolveAction("Ctrl+Alt+B", out var actionId));
        Assert.Equal(ShortcutActionIds.ToggleRightDrawer, actionId);

        Assert.True(vm.TryResolveAction("ctrl+shift+l", out actionId));
        Assert.Equal(ShortcutActionIds.ToggleTheme, actionId);

        Assert.True(vm.TryResolveAction("Ctrl+,", out actionId));
        Assert.Equal(ShortcutActionIds.OpenSettings, actionId);

        Assert.False(vm.TryResolveAction("A", out _));
        Assert.False(vm.TryResolveAction("Ctrl+Shift+Q", out _));
    }

    [Fact]
    public void Shortcuts_corrupt_or_missing_file_falls_back_to_defaults()
    {
        var path = TempFile("shortcuts-corrupt.json");
        File.WriteAllText(path, "{ this is not json");
        var vm = new ShortcutsViewModel(path);
        Assert.Equal("Ctrl+K", vm.GetGesture(ShortcutActionIds.CommandPalette));

        var vm2 = new ShortcutsViewModel(Path.Combine(_tempDir, "does-not-exist", "shortcuts.json"));
        Assert.Equal(9, vm2.Items.Count);
    }

    [Fact]
    public void Shortcuts_document_round_trips_through_the_source_generated_context()
    {
        var doc = new ShortcutConfigDocument
        {
            Bindings = new Dictionary<string, string> { [ShortcutActionIds.CommandPalette] = "Ctrl+Shift+P" },
        };
        var json = ZCodeJson.Serialize(doc);
        var back = ZCodeJson.Deserialize<ShortcutConfigDocument>(json);
        Assert.NotNull(back);
        Assert.Equal(1, back!.Version);
        Assert.Equal("Ctrl+Shift+P", back.Bindings[ShortcutActionIds.CommandPalette]);
        Assert.NotNull(ZCodeJson.Deserialize<ShortcutConfigDocument>("{\"version\":1}"));
    }

    // ── MCP structured form ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Mcp_structured_stdio_form_saves_json()
    {
        var fake = new RecordingMcpService();
        var vm = new McpViewModel(fake);

        vm.OpenNewServerEditor();
        Assert.False(vm.IsJsonMode);
        Assert.True(vm.IsFormMode);
        Assert.Equal("stdio", vm.TransportType);
        Assert.True(vm.IsStdioTransport);
        Assert.Equal("npx", vm.Command);

        vm.Name = "files";
        vm.ArgsText = "-y\n@modelcontextprotocol/server-filesystem";
        vm.EnvText = "API_KEY=sk-123";
        await vm.SaveAsync();

        Assert.Equal("files", fake.LastSavedName);
        var config = fake.LastConfig!.Value;
        Assert.Equal("stdio", config.GetProperty("type").GetString());
        Assert.Equal("npx", config.GetProperty("command").GetString());
        Assert.Equal(2, config.GetProperty("args").GetArrayLength());
        Assert.Equal("@modelcontextprotocol/server-filesystem", config.GetProperty("args")[1].GetString());
        Assert.Equal("sk-123", config.GetProperty("env").GetProperty("API_KEY").GetString());
        Assert.False(config.TryGetProperty("headers", out _));
    }

    [Fact]
    public async Task Mcp_structured_http_form_saves_url_and_headers()
    {
        var fake = new RecordingMcpService();
        var vm = new McpViewModel(fake);

        vm.OpenNewServerEditor();
        vm.Name = "remote";
        vm.TransportType = "http";
        Assert.False(vm.IsStdioTransport);
        Assert.True(vm.IsRemoteTransport);
        vm.ServerUrl = "https://mcp.example.com/mcp";
        vm.HeadersText = "Authorization: Bearer abc\nX-Trace: 1";
        await vm.SaveAsync();

        var config = fake.LastConfig!.Value;
        Assert.Equal("http", config.GetProperty("type").GetString());
        Assert.Equal("https://mcp.example.com/mcp", config.GetProperty("url").GetString());
        Assert.Equal(2, config.GetProperty("headers").EnumerateObject().Count());
        Assert.Equal("Bearer abc", config.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.False(config.TryGetProperty("command", out _));
    }

    [Fact]
    public async Task Mcp_http_form_rejects_invalid_url_without_saving()
    {
        var fake = new RecordingMcpService();
        var vm = new McpViewModel(fake);
        vm.OpenNewServerEditor();
        vm.Name = "bad";
        vm.TransportType = "sse";
        vm.ServerUrl = "ftp://nope";
        await vm.SaveAsync();
        Assert.Null(fake.LastSavedName);
        Assert.Contains("http(s)", vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_form_preserves_extra_fields_like_disabledTools_and_timeout()
    {
        var fake = new RecordingMcpService();
        var vm = new McpViewModel(fake);

        var existing = ObjectOf("""
        {
          "command": "npx",
          "args": ["-y", "pkg"],
          "env": { "TOKEN": "t" },
          "disabled": false,
          "disabledTools": ["danger"],
          "timeout": 30
        }
        """);
        vm.SelectedServer = new McpServerRowViewModel(new McpServerDto
        {
            Name = "kept",
            Enabled = true,
            Config = existing,
        });

        Assert.False(vm.IsJsonMode);
        Assert.Equal("npx", vm.Command);
        Assert.Equal("-y\npkg", vm.ArgsText);
        Assert.Equal("TOKEN=t", vm.EnvText); // KEY=VALUE round-trips as KEY= VALUE

        vm.ArgsText = "-y\npkg\n--verbose";
        await vm.SaveAsync();

        var config = fake.LastConfig!.Value;
        Assert.Equal(3, config.GetProperty("args").GetArrayLength());
        Assert.False(config.GetProperty("disabled").GetBoolean());
        Assert.Equal("danger", config.GetProperty("disabledTools")[0].GetString());
        Assert.Equal(30, config.GetProperty("timeout").GetInt32());
        Assert.Equal("t", config.GetProperty("env").GetProperty("TOKEN").GetString());
    }
    [Fact]
    public void Mcp_invalid_json_prevents_switching_to_form_mode()
    {
        var vm = new McpViewModel(new RecordingMcpService());
        vm.OpenNewServerEditor();
        vm.SwitchToJsonMode();
        Assert.True(vm.IsJsonMode);

        vm.ConfigJson = "{ not json";
        vm.SwitchToFormMode();
        Assert.True(vm.IsJsonMode);
        Assert.Contains("JSON 无效", vm.StatusText, StringComparison.Ordinal);

        vm.ConfigJson = "{\"type\":\"http\",\"url\":\"https://x.example/mcp\"}";
        vm.SwitchToFormMode();
        Assert.False(vm.IsJsonMode);
        Assert.Equal("http", vm.TransportType);
        Assert.Equal("https://x.example/mcp", vm.ServerUrl);
    }

    [Fact]
    public void Mcp_switch_to_json_mode_serializes_the_form()
    {
        var vm = new McpViewModel(new RecordingMcpService());
        vm.OpenNewServerEditor();
        vm.Command = "uvx";
        vm.ArgsText = "--from\nmcp-server\trun";
        vm.SwitchToJsonMode();

        Assert.True(vm.IsJsonMode);
        using var doc = JsonDocument.Parse(vm.ConfigJson);
        Assert.Equal("uvx", doc.RootElement.GetProperty("command").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("args").GetArrayLength());
    }

    // ── Automation run line localization ──────────────────────────────────────────────────

    [Theory]
    [InlineData("queued", "排队中")]
    [InlineData("running", "运行中")]
    [InlineData("in_progress", "运行中")]
    [InlineData("did_fail", null)]
    [InlineData("dispatch_failed", "派发失败")]
    [InlineData("paused", "已暂停")]
    [InlineData("skipped", "已跳过")]
    [InlineData("cancelled", "已取消")]
    public void Automation_run_line_localizes_dispatch_status(string status, string? expected)
    {
        var run = new AutomationRunDto
        {
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Trigger = "schedule",
            DispatchStatus = status,
        };
        var line = AutomationOffPeakViewModel.FormatRunLine(run);
        Assert.Contains("定时触发", line, StringComparison.Ordinal);
        if (expected is not null)
        {
            Assert.Contains(expected, line, StringComparison.Ordinal);
            Assert.DoesNotContain(status, line, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("succeeded", null, "成功", null)]
    [InlineData("succeeded", "succeeded", "成功", null)]
    [InlineData("failed", "failed", "失败", null)]
    [InlineData("dispatched", "running", "已派发/运行中", null)]
    [InlineData("dispatch_failed", null, "派发失败", null)]
    [InlineData("paused", null, "已暂停", null)]
    public void Automation_run_line_collapses_duplicate_statuses(string dispatch, string? outcome,
        string expectedStatus, string? unused)
    {
        _ = unused;
        var run = new AutomationRunDto
        {
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Trigger = "manual",
            DispatchStatus = dispatch,
            Outcome = outcome,
        };
        var line = AutomationOffPeakViewModel.FormatRunLine(run);
        Assert.Contains("手动触发", line, StringComparison.Ordinal);
        Assert.Contains(expectedStatus, line, StringComparison.Ordinal);
        Assert.DoesNotContain("成功/成功", line, StringComparison.Ordinal);
        Assert.DoesNotContain("—", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Automation_run_line_never_leaks_raw_session_ids()
    {
        var run = new AutomationRunDto
        {
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Trigger = "schedule",
            DispatchStatus = "succeeded",
            SessionId = "sess_01HZX8Y9ABCDEF",
        };
        var line = AutomationOffPeakViewModel.FormatRunLine(run);
        Assert.DoesNotContain("sess_", line, StringComparison.Ordinal);
        Assert.Contains("已关联会话", line, StringComparison.Ordinal);

        var noSession = AutomationOffPeakViewModel.FormatRunLine(run with { SessionId = null });
        Assert.DoesNotContain("已关联会话", noSession, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Automation_run_history_renders_localized_lines_from_the_service()
    {
        var service = new RunHistoryAutomationService(
        [
            new AutomationRunDto { CreatedAt = 1_700_000_000_000, Trigger = "schedule", DispatchStatus = "queued" },
            new AutomationRunDto { CreatedAt = 1_700_000_060_000, Trigger = "manual", DispatchStatus = "running" },
            new AutomationRunDto
            {
                CreatedAt = 1_700_000_120_000,
                Trigger = "cron",
                DispatchStatus = "succeeded",
                Outcome = "succeeded",
                SessionId = "sess_01HZX8Y9ABCDEF",
            },
            new AutomationRunDto { CreatedAt = 1_700_000_180_000, Trigger = "schedule", DispatchStatus = "failed" },
            new AutomationRunDto { CreatedAt = 1_700_000_240_000, Trigger = "schedule", DispatchStatus = "dispatch_failed" },
            new AutomationRunDto { CreatedAt = 1_700_000_300_000, Trigger = "schedule", DispatchStatus = "paused" },
        ]);
        var vm = new AutomationOffPeakViewModel(service);
        await vm.LoadAsync();
        vm.SelectedAutomation = vm.Automations[0];
        await vm.LoadRunsAsync();

        Assert.Equal(6, vm.AutomationRunLines.Count);
        Assert.Contains("排队中", vm.AutomationRunLines[0], StringComparison.Ordinal);
        Assert.Contains("手动触发", vm.AutomationRunLines[1], StringComparison.Ordinal);
        Assert.Contains("运行中", vm.AutomationRunLines[1], StringComparison.Ordinal);
        Assert.Contains("定时触发", vm.AutomationRunLines[2], StringComparison.Ordinal);
        Assert.Contains("成功", vm.AutomationRunLines[2], StringComparison.Ordinal);
        Assert.Contains("失败", vm.AutomationRunLines[3], StringComparison.Ordinal);
        Assert.Contains("派发失败", vm.AutomationRunLines[4], StringComparison.Ordinal);
        Assert.Contains("已暂停", vm.AutomationRunLines[5], StringComparison.Ordinal);
        Assert.All(vm.AutomationRunLines, line =>
        {
            Assert.DoesNotContain("sess_", line, StringComparison.Ordinal);
            Assert.DoesNotContain("queued", line, StringComparison.Ordinal);
        });
        Assert.Contains(vm.AutomationRunLines, line => line.Contains("已关联会话", StringComparison.Ordinal));
    }

    // ── Model dropdowns ───────────────────────────────────────────────────────────────────

    [Fact]
    public void Automation_SelectedModelChoice_populates_provider_and_model_ids()
    {
        var vm = new AutomationOffPeakViewModel();
        vm.SyncAvailableModels(Catalog());
        Assert.Equal("默认（跟随工作区）", vm.AvailableModelChoices[0].Label);
        Assert.Equal(string.Empty, vm.AvailableModelChoices[0].ProviderId);
        Assert.Equal(3, vm.AvailableModelChoices.Count);

        var choice = vm.AvailableModelChoices.Single(c => c.ModelId == "gpt-5");
        vm.SelectedModelChoice = choice;
        Assert.Equal("openai", vm.ProviderId);
        Assert.Equal("gpt-5", vm.ModelId);

        vm.SelectedModelChoice = ModelChoiceOption.Default;
        Assert.Empty(vm.ProviderId);
        Assert.Empty(vm.ModelId);

        // Direct id overrides (custom values / tests) still work and sync back to a known choice.
        vm.ProviderId = "openai";
        vm.ModelId = "gpt-5";
        Assert.Equal("gpt-5", vm.SelectedModelChoice?.ModelId);

        vm.ProviderId = "custom";
        vm.ModelId = "unknown";
        Assert.Same(ModelChoiceOption.Default, vm.SelectedModelChoice);
    }

    [Fact]
    public void Subagents_SelectedBuiltInModelChoice_populates_provider_and_model_ids()
    {
        var vm = new SubagentsViewModel();
        vm.SyncAvailableModels(Catalog());

        Assert.Equal("默认（跟随工作区）", vm.AvailableModelChoices[0].Label);
        var choice = vm.AvailableModelChoices.Single(c => c.ModelId == "claude-x" && c.ProviderId == "anthropic");
        vm.SelectedBuiltInModelChoice = choice;

        Assert.Equal("anthropic", vm.BuiltInProviderId);
        Assert.Equal("claude-x", vm.BuiltInModelId);

        vm.BuiltInProviderId = "openai";
        vm.BuiltInModelId = "gpt-5";
        Assert.Equal("gpt-5", vm.SelectedBuiltInModelChoice?.ModelId);
    }

    [Fact]
    public void Mcp_raw_json_typing_does_not_overwrite_buffer_and_env_uses_no_space()
    {
        var vm = new McpViewModel();
        vm.OpenNewServerEditor();
        vm.SwitchToJsonMode();

        const string customJson = "{\"type\":\"http\",\"url\":\"https://mcp.example.com/sse\",\"timeout\":45}";
        vm.ConfigJson = customJson;
        // Raw JSON mode must preserve exact user buffer without reformatting or injecting npx.
        Assert.Equal(customJson, vm.ConfigJson);

        // Switching to form mode formats env cleanly without a space after '='.
        vm.ConfigJson = "{\"command\":\"uvx\",\"args\":[\"srv\"],\"env\":{\"API_KEY\":\"val123\"}}";
        vm.SwitchToFormMode();
        Assert.True(vm.IsFormMode);
        Assert.Equal("API_KEY=val123", vm.EnvText);
    }

    [Fact]
    public void Shortcuts_plus_key_and_duplicate_file_entries_are_handled_safely()
    {
        Assert.Equal("Ctrl++", ShortcutsViewModel.NormalizeGestureString("Ctrl++"));

        Directory.CreateDirectory(_tempDir);
        var file = Path.Combine(_tempDir, "dup-shortcuts.json");
        File.WriteAllText(file, """
        {
          "version": 1,
          "bindings": {
            "command_palette": "Ctrl+Shift+P",
            "new_session": "Ctrl+Shift+P"
          }
        }
        """);

        var vm = new ShortcutsViewModel(file);
        Assert.True(vm.TryResolveAction("Ctrl+Shift+P", out var winner));
        Assert.Equal(ShortcutActionIds.CommandPalette, winner);
        // Duplicate gesture on second action must be rejected so it retains its default.
        var newSession = vm.Items.Single(i => i.ActionId == ShortcutActionIds.NewSession);
        Assert.Equal("Ctrl+N", newSession.DisplayGesture);
    }

    private static ModelDescriptor[] Catalog() =>
    [
        new("openai", "gpt-5", "GPT-5", null, false, true, "OpenAI"),
        new("anthropic", "claude-x", "Claude X", null, false, true, "Anthropic"),
    ];

    private static JsonElement ObjectOf(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }

    private sealed class RunHistoryAutomationService(AutomationRunDto[] runs) : IAutomationOffPeakService
    {
        public Task<AutomationListResult> ListAutomationsAsync(string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new AutomationListResult
            {
                Automations =
                [
                    new AutomationDto { AutomationId = "auto-1", Title = "夜间巡检", Prompt = "check", CronExpr = "0 2 * * *" },
                ],
            });

        public Task<AutomationDto> CreateAutomationAsync(AutomationSaveParams automation,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<AutomationDto> UpdateAutomationAsync(AutomationSaveParams automation,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> DeleteAutomationAsync(string automationId, string? workspacePath = null,
            CancellationToken ct = default) => Task.FromResult(true);

        public Task<AutomationDto> PauseAutomationAsync(string automationId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AutomationDto> ResumeAutomationAsync(string automationId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AutomationDto> RestartAutomationAsync(string automationId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AutomationRunNowResult> RunAutomationNowAsync(string automationId,
            CancellationToken ct = default) =>
            Task.FromResult(new AutomationRunNowResult { Status = "queued", AutomationId = automationId });

        public Task<AutomationRunsResult> ListAutomationRunsAsync(string automationId,
            CancellationToken ct = default) =>
            Task.FromResult(new AutomationRunsResult { AutomationId = automationId, Runs = runs });

        public Task<OffPeakListResult> ListOffPeakAsync(CancellationToken ct = default) =>
            Task.FromResult(new OffPeakListResult());

        public Task<OffPeakSupportDto> GetOffPeakSupportAsync(CancellationToken ct = default) =>
            Task.FromResult(new OffPeakSupportDto());

        public Task<OffPeakTaskDto> UpdateOffPeakAsync(OffPeakUpdateParams update,
            CancellationToken ct = default) => throw new NotSupportedException();

        public Task<OffPeakTaskDto> PauseOffPeakAsync(string offPeakTaskId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<OffPeakTaskDto> ResumeOffPeakAsync(string offPeakTaskId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteOffPeakAsync(string offPeakTaskId, CancellationToken ct = default) =>
            Task.FromResult(true);
    }

    private sealed class RecordingMcpService : IMcpService
    {
        private readonly List<McpServerDto> _servers = [];

        public string? LastSavedName { get; private set; }
        public JsonElement? LastConfig { get; private set; }

        public Task<McpListResult> ListAsync(string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new McpListResult { Servers = _servers.ToArray() });

        public Task<McpListResult> SaveAsync(string name, JsonElement config, string? projectPath = null,
            string? workspacePath = null, CancellationToken ct = default)
        {
            LastSavedName = name;
            LastConfig = config;
            _servers.RemoveAll(server => server.Name == name);
            _servers.Add(new McpServerDto { Name = name, Enabled = true, Config = config });
            return Task.FromResult(new McpListResult { Servers = _servers.ToArray() });
        }

        public Task<McpListResult> DeleteAsync(string name, string? projectPath = null, string? source = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new McpListResult { Servers = _servers.ToArray() });

        public Task<McpListResult> SetEnabledAsync(string name, bool enabled, string? projectPath = null,
            string? source = null, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new McpListResult { Servers = _servers.ToArray() });
    }
}
