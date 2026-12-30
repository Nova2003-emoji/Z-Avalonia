using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.ViewModels.Settings;

namespace ZCode.GuiTests;

/// <summary>T04–T07, T35–T36, T44 — inline Settings search, custom provider multi-model, connectivity, usage/export.</summary>
public sealed class SettingsAndProviderGuiTests
{
    private static readonly string[] SampleModels =
    [
        "auto/auto",
        "auto/deepseek-v4.1-flash",
        "auto/glm-5.3-flash",
    ];

    [AvaloniaFact]
    public async Task T04_SettingsSearchBox_filters_subpages_live_and_clears_cleanly()
    {
        await using var h = await GuiTestHarness.CreateAsync();
        var win = h.OpenSettings();

        var search = GuiTestHarness.FindById<TextBox>(win, "SettingsSearchBox");
        Assert.True(h.ViewModel.Settings.ShowNavAppearance);
        Assert.True(h.ViewModel.Settings.ShowNavProviders);
        Assert.True(h.ViewModel.Settings.ShowNavProjects);
        Assert.True(h.ViewModel.Settings.ShowGroupBasics);
        Assert.True(h.ViewModel.Settings.ShowGroupAgent);
        Assert.True(h.ViewModel.Settings.ShowGroupData);

        search.Text = "Provider";
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.Settings.IsSearching);
        Assert.True(h.ViewModel.Settings.ShowNavProviders);
        Assert.False(h.ViewModel.Settings.ShowNavAppearance);
        Assert.False(h.ViewModel.Settings.ShowGroupAgent);
        Assert.False(h.ViewModel.Settings.ShowGroupData);

        search.Text = string.Empty;
        GuiTestHarness.PumpUi();
        Assert.False(h.ViewModel.Settings.IsSearching);
        Assert.True(h.ViewModel.Settings.ShowNavAppearance);
        Assert.True(h.ViewModel.Settings.ShowNavProjects);
    }

    [AvaloniaFact]
    public async Task T05_ProviderFetchModels_does_not_auto_add_auto_auto_and_saves_checked_models()
    {
        var fake = new FakeSettingsProviderHolder();
        await using var h = await GuiTestHarness.CreateAsync(
            wrapSettingsProvider: inner => fake.Wrap(inner, SampleModels));
        var win = h.OpenSettings();

        h.ViewModel.Settings.SelectPage("providers");
        await GuiTestHarness.WaitUntilAsync(
            () => h.ViewModel.Settings.ProviderStatusText.Contains("revision", StringComparison.Ordinal));
        GuiTestHarness.PumpUi();

        h.ViewModel.Settings.NewManagedProviderCommand.Execute(null);
        h.ViewModel.Settings.ProviderName = "Acme Test";
        h.ViewModel.Settings.ProviderBaseUrl = "https://example.com/v1";
        h.ViewModel.Settings.ProviderApiKey = "test-api-key-placeholder";
        GuiTestHarness.PumpUi();

        var fetchBtn = GuiTestHarness.FindById<Button>(win, "ProviderFetchModelsButton");
        GuiTestHarness.ClickButton(fetchBtn);
        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Settings.SelectableProviderModels.Count == 3);

        // Critical invariant: auto/auto must NOT be auto-selected or auto-added to ProviderModelId.
        Assert.DoesNotContain("auto/auto", h.ViewModel.Settings.ProviderModelId, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, h.ViewModel.Settings.ProviderModelId);

        // Check 2 real CheckBox controls in the visual tree (skip auto/auto).
        var boxes = GuiTestHarness.FindAll<CheckBox>(win)
            .Where(cb => cb.DataContext is SelectableProviderModelViewModel m && m.ModelId != "auto/auto")
            .Take(2)
            .ToList();
        Assert.Equal(2, boxes.Count);
        foreach (var box in boxes)
        {
            box.IsChecked = true;
        }
        GuiTestHarness.PumpUi();

        Assert.Contains("auto/deepseek-v4.1-flash", h.ViewModel.Settings.ProviderModelId, StringComparison.Ordinal);
        Assert.Contains("auto/glm-5.3-flash", h.ViewModel.Settings.ProviderModelId, StringComparison.Ordinal);
        Assert.DoesNotContain("auto/auto", h.ViewModel.Settings.ProviderModelId, StringComparison.Ordinal);

        var saveBtn = GuiTestHarness.FindById<Button>(win, "ProviderSaveButton");
        GuiTestHarness.ClickButton(saveBtn);
        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Settings.ProviderStatusText.Contains("已保存", StringComparison.Ordinal));

        Assert.NotNull(fake.LastSaved);
        Assert.Equal(2, fake.LastSaved!.Models.Count());
        Assert.DoesNotContain(fake.LastSaved.Models, m => m.ModelId == "auto/auto");

        var testBtn = GuiTestHarness.FindById<Button>(win, "ProviderTestButton");
        GuiTestHarness.ClickButton(testBtn);
        await GuiTestHarness.WaitUntilAsync(() => h.ViewModel.Settings.ProviderStatusText.Contains("连通性正常", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task T06_ProviderTest_with_empty_models_shows_friendly_chinese_message()
    {
        await using var h = await GuiTestHarness.CreateAsync(
            wrapSettingsProvider: inner => new EmptyModelsTestProviderService(inner));
        var win = h.OpenSettings();

        h.ViewModel.Settings.SelectPage("providers");
        await GuiTestHarness.WaitUntilAsync(
            () => h.ViewModel.Settings.ProviderStatusText.Contains("revision", StringComparison.Ordinal));
        GuiTestHarness.PumpUi();

        var emptyProvider = new ProviderRowViewModel(new ProviderDto
        {
            ProviderId = "prov_empty",
            ProviderName = "Empty Provider",
            Enabled = true,
            BaseUrl = "https://example.com/v1",
            ApiType = "openai-chat-completions",
            Models = [],
        });

        await h.ViewModel.Settings.TestManagedProviderAsync(emptyProvider);
        GuiTestHarness.PumpUi();

        Assert.Equal("请先至少勾选或填写 1 个模型后再测试连通性", h.ViewModel.Settings.ProviderStatusText);
        Assert.DoesNotContain("provider.no-models", h.ViewModel.Settings.ProviderStatusText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task T07_ProviderTest_translates_raw_provider_no_models_error()
    {
        await using var h = await GuiTestHarness.CreateAsync(
            wrapSettingsProvider: inner => new EmptyModelsTestProviderService(inner));
        h.OpenSettings();

        h.ViewModel.Settings.SelectPage("providers");
        // Wait for OpenSettings()'s background LoadManagedProvidersAsync to settle so its status
        // update cannot race with and overwrite the TestManagedProviderAsync error message below.
        await GuiTestHarness.WaitUntilAsync(
            () => h.ViewModel.Settings.ProviderStatusText.Contains("revision", StringComparison.Ordinal));
        GuiTestHarness.PumpUi();
        var provider = new ProviderRowViewModel(new ProviderDto
        {
            ProviderId = "prov_raw",
            ProviderName = "Raw Error Provider",
            Enabled = true,
            BaseUrl = "https://example.com/v1",
            ApiType = "openai-chat-completions",
            Models = [new ProviderModelDto { ModelId = "m1" }],
        });

        await h.ViewModel.Settings.TestManagedProviderAsync(provider);
        GuiTestHarness.PumpUi();

        Assert.Equal("请先至少勾选或填写 1 个模型后再测试连通性", h.ViewModel.Settings.ProviderStatusText);
        Assert.DoesNotContain("provider.no-models", h.ViewModel.Settings.ProviderStatusText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task T35_T36_Usage_subpage_renders_and_export_command_executes()
    {
        await using var h = await GuiTestHarness.CreateAsync();

        h.ViewModel.ClientPlugins.Install(ZCode.Domain.Models.ClientPluginIds.ContextInsights);
        GuiTestHarness.PumpUi();

        await h.ViewModel.OpenInsightsPageCommand.ExecuteAsync(null);
        GuiTestHarness.PumpUi();

        Assert.True(h.ViewModel.IsInsightsPageOpen);
        Assert.True(h.ViewModel.IsSidebarShown);
        Assert.NotNull(h.ViewModel.Settings.UsageDetail);

        var exportCsv = GuiTestHarness.FindAll<Button>(h.Window)
            .FirstOrDefault(b => Equals(b.Content, "导出 CSV"));
        Assert.NotNull(exportCsv);

        GuiTestHarness.ClickButton(exportCsv!);
        await GuiTestHarness.WaitUntilAsync(() => !string.IsNullOrWhiteSpace(h.ViewModel.Settings.UsageDetail!.ExportStatusText));
        Assert.DoesNotContain("正在导出", h.ViewModel.Settings.UsageDetail!.ExportStatusText, StringComparison.Ordinal);
    }


    [AvaloniaFact]
    public async Task T44_ModelSettings_MasterDetail_and_ToggleSwitch_render_cleanly()
    {
        var fake = new FakeSettingsProviderHolder();
        await using var h = await GuiTestHarness.CreateAsync(
            wrapSettingsProvider: inner => fake.Wrap(inner, SampleModels));
        var win = h.OpenSettings();

        h.ViewModel.Settings.SelectPage("providers");
        await GuiTestHarness.WaitUntilAsync(
            () => h.ViewModel.Settings.ProviderStatusText.Contains("revision", StringComparison.Ordinal));
        GuiTestHarness.PumpUi();

        var provider = new ProviderRowViewModel(new ProviderDto
        {
            ProviderId = "prov_m93",
            ProviderName = "Official Style Provider",
            Enabled = true,
            BaseUrl = "https://api.example.com/v1",
            ApiType = "openai-chat-completions",
            HasApiKey = true,
            Models =
            [
                new ProviderModelDto { ModelId = "gpt-5", ContextWindow = 1_000_000, Enabled = true },
                new ProviderModelDto { ModelId = "deepseek-v4", ContextWindow = 272_000, Enabled = false },
            ],
        });
        h.ViewModel.Settings.ManagedProviders.Add(provider);
        h.ViewModel.Settings.SelectedManagedProvider = provider;
        GuiTestHarness.PumpUi();

        // Status dot & row synchronization
        Assert.True(provider.IsStatusReady);
        Assert.False(provider.IsStatusWarning);
        Assert.False(provider.IsStatusDisabled);
        Assert.Equal("2 个模型", provider.ModelCountLabel);

        Assert.Equal(2, h.ViewModel.Settings.SelectedProviderModelRows.Count);
        Assert.Equal("1M", h.ViewModel.Settings.SelectedProviderModelRows[0].ContextWindowLabel);
        Assert.Equal("272K", h.ViewModel.Settings.SelectedProviderModelRows[1].ContextWindowLabel);
        Assert.True(h.ViewModel.Settings.SelectedProviderModelRows[0].IsEnabled);
        Assert.False(h.ViewModel.Settings.SelectedProviderModelRows[1].IsEnabled);

        // API key eye toggle
        Assert.False(h.ViewModel.Settings.IsApiKeyVisible);
        h.ViewModel.Settings.ToggleApiKeyVisibilityCommand.Execute(null);
        GuiTestHarness.PumpUi();
        Assert.True(h.ViewModel.Settings.IsApiKeyVisible);

        // Inline add model flow
        h.ViewModel.Settings.ToggleAddModelPanelCommand.Execute(null);
        Assert.True(h.ViewModel.Settings.IsAddModelPanelOpen);
        h.ViewModel.Settings.NewModelId = "claude-sonnet";
        h.ViewModel.Settings.NewModelContextWindow = "200K";
        h.ViewModel.Settings.NewModelSupportsVision = true;
        await h.ViewModel.Settings.ConfirmAddModelAsync();
        GuiTestHarness.PumpUi();
        Assert.False(h.ViewModel.Settings.IsAddModelPanelOpen);
        Assert.Equal(3, h.ViewModel.Settings.SelectedProviderModelRows.Count);
        Assert.Equal("200K", h.ViewModel.Settings.SelectedProviderModelRows[2].ContextWindowLabel);
        Assert.True(h.ViewModel.Settings.SelectedProviderModelRows[2].SupportsVision);

        // Custom ToggleSwitch theme rendered with no On/Off text
        var toggles = GuiTestHarness.FindAll<ToggleSwitch>(win).ToList();
        Assert.NotEmpty(toggles);
        Assert.All(toggles, t =>
        {
            Assert.True(string.IsNullOrEmpty(t.OnContent?.ToString()));
            Assert.True(string.IsNullOrEmpty(t.OffContent?.ToString()));
        });
    }

    private sealed class FakeSettingsProviderHolder
    {
        public ProviderSaveParams? LastSaved { get; private set; }

        public ISettingsProviderService Wrap(ISettingsProviderService inner, string[] models) =>
            new FakeSettingsProviderService(inner, models, saved => LastSaved = saved);
    }

    private sealed class FakeSettingsProviderService(
        ISettingsProviderService inner,
        string[] models,
        Action<ProviderSaveParams> onSaved) : ISettingsProviderService
    {
        private readonly List<ProviderDto> _providers = [];

        public Task<SettingResult> GetSettingsAsync(string? workspacePath = null, CancellationToken ct = default) =>
            inner.GetSettingsAsync(workspacePath, ct);
        public Task<SettingResult> UpdateSettingsAsync(Dictionary<string, JsonElement> patch, string? workspacePath = null, CancellationToken ct = default) =>
            inner.UpdateSettingsAsync(patch, workspacePath, ct);
        public Task<UserInstructionsResult> GetUserInstructionsAsync(string? workspacePath = null, CancellationToken ct = default) =>
            inner.GetUserInstructionsAsync(workspacePath, ct);
        public Task<UserInstructionsResult> SaveUserInstructionsAsync(string content, string? workspacePath = null, CancellationToken ct = default) =>
            inner.SaveUserInstructionsAsync(content, workspacePath, ct);
        public Task<ProviderListResult> ListProvidersAsync(string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new ProviderListResult { Providers = [.. _providers], Revision = _providers.Count });
        public Task<ProviderSaveResult> SaveProviderAsync(ProviderSaveParams provider, CancellationToken ct = default)
        {
            onSaved(provider);
            var dto = new ProviderDto
            {
                ProviderId = provider.ProviderId ?? "prov_saved_1",
                ProviderName = provider.ProviderName,
                Enabled = provider.Enabled,
                BaseUrl = provider.BaseUrl,
                ApiType = provider.ApiType,
                HasApiKey = true,
                Models = provider.Models.Select(m => new ProviderModelDto { ModelId = m.ModelId, ContextWindow = m.ContextWindow ?? 0, Enabled = m.Enabled }).ToArray(),
            };
            _providers.RemoveAll(p => p.ProviderId == dto.ProviderId);
            _providers.Add(dto);
            return Task.FromResult(new ProviderSaveResult { Provider = dto, Revision = _providers.Count });
        }
        public Task<ProviderDeleteResult> DeleteProviderAsync(string providerId, CancellationToken ct = default)
        {
            _providers.RemoveAll(p => p.ProviderId == providerId);
            return Task.FromResult(new ProviderDeleteResult { Deleted = providerId, Revision = _providers.Count });
        }
        public Task<ProviderSetEnabledResult> SetProviderEnabledAsync(string providerId, bool enabled, CancellationToken ct = default) =>
            Task.FromResult(new ProviderSetEnabledResult { Provider = (_providers.FirstOrDefault(p => p.ProviderId == providerId) ?? new ProviderDto { ProviderId = providerId }) with { Enabled = enabled }, Revision = _providers.Count });
        public Task<ProviderTestResult> TestProviderConnectivityAsync(string providerId, string? modelId = null, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new ProviderTestResult { Success = true, Message = "OK (mock)" });
        public Task<ProviderListModelsResult> ListModelsAsync(ProviderListModelsParams parameters, CancellationToken ct = default) =>
            Task.FromResult(new ProviderListModelsResult { BaseUrl = parameters.BaseUrl ?? "https://example.com/v1", Models = [.. models] });
    }

    private sealed class EmptyModelsTestProviderService(ISettingsProviderService inner) : ISettingsProviderService
    {
        public Task<SettingResult> GetSettingsAsync(string? workspacePath = null, CancellationToken ct = default) =>
            inner.GetSettingsAsync(workspacePath, ct);
        public Task<SettingResult> UpdateSettingsAsync(Dictionary<string, JsonElement> patch, string? workspacePath = null, CancellationToken ct = default) =>
            inner.UpdateSettingsAsync(patch, workspacePath, ct);
        public Task<UserInstructionsResult> GetUserInstructionsAsync(string? workspacePath = null, CancellationToken ct = default) =>
            inner.GetUserInstructionsAsync(workspacePath, ct);
        public Task<UserInstructionsResult> SaveUserInstructionsAsync(string content, string? workspacePath = null, CancellationToken ct = default) =>
            inner.SaveUserInstructionsAsync(content, workspacePath, ct);
        public Task<ProviderListResult> ListProvidersAsync(string? workspacePath = null, CancellationToken ct = default) =>
            inner.ListProvidersAsync(workspacePath, ct);
        public Task<ProviderSaveResult> SaveProviderAsync(ProviderSaveParams provider, CancellationToken ct = default) =>
            inner.SaveProviderAsync(provider, ct);
        public Task<ProviderDeleteResult> DeleteProviderAsync(string providerId, CancellationToken ct = default) =>
            inner.DeleteProviderAsync(providerId, ct);
        public Task<ProviderSetEnabledResult> SetProviderEnabledAsync(string providerId, bool enabled, CancellationToken ct = default) =>
            inner.SetProviderEnabledAsync(providerId, enabled, ct);
        public Task<ProviderTestResult> TestProviderConnectivityAsync(string providerId, string? modelId = null, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new ProviderTestResult { Success = false, Message = "provider.no-models" });
        public Task<ProviderListModelsResult> ListModelsAsync(ProviderListModelsParams parameters, CancellationToken ct = default) =>
            inner.ListModelsAsync(parameters, ct);
    }
}
