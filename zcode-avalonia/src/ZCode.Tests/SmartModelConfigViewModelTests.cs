using System.Text.Json;
using Xunit;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

public sealed class SmartModelConfigViewModelTests
{
    [Fact]
    public async Task Fetching_and_selecting_models_uses_smart_context_window_instead_of_200k_default()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var fakeProviderService = new SmartStubProviderService();
        using var settings = new SettingsViewModel(
            stack.Host,
            stack.AuthModels,
            () => null,
            new SettingsFeatureServices { SettingsProvider = fakeProviderService });

        settings.ProviderBaseUrl = "https://api.example.com/v1";
        await settings.FetchProviderModelsAsync();

        Assert.Equal(3, settings.SelectableProviderModels.Count);
        var gptSelectable = settings.SelectableProviderModels.Single(m => m.ModelId == "gpt-5.4");
        Assert.True(gptSelectable.MatchedSmartConfig);
        Assert.Equal(1_050_000, gptSelectable.ContextWindow);
        Assert.Equal("1.1M", gptSelectable.ContextWindowLabel);
        Assert.True(gptSelectable.SupportsVision);
        Assert.Contains("2 个已匹配智能配置", settings.ProviderModelListText);

        // Selecting the fetched model populates ProviderModelRowViewModel with smart config (not 200K!).
        gptSelectable.IsSelected = true;
        var row = Assert.Single(settings.SelectedProviderModelRows);
        Assert.Equal("gpt-5.4", row.ModelId);
        Assert.Equal(1_050_000, row.ContextWindow);
        Assert.True(row.SupportsVision);
        Assert.True(row.MatchedSmartConfig);
    }

    [Fact]
    public async Task Typing_new_model_id_matches_smart_config_and_respects_manual_context_override()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var fakeProviderService = new SmartStubProviderService();
        using var settings = new SettingsViewModel(
            stack.Host,
            stack.AuthModels,
            () => null,
            new SettingsFeatureServices { SettingsProvider = fakeProviderService });

        settings.ToggleAddModelPanel();
        Assert.True(settings.IsAddModelPanelOpen);

        // Typing a known model ID auto-fills context window & vision and lights up the smart-config badge.
        settings.NewModelId = "gpt-5.4";
        await Task.Delay(30);
        Assert.True(settings.IsNewModelSmartConfigMatched);
        Assert.Equal("1050000", settings.NewModelContextWindow);
        Assert.True(settings.NewModelSupportsVision);

        // Manual override of context window is respected when confirming.
        settings.NewModelContextWindow = "512K";
        await settings.ConfirmAddModelAsync();
        var added = Assert.Single(settings.SelectedProviderModelRows);
        Assert.Equal(512_000, added.ContextWindow);
        Assert.True(added.MatchedSmartConfig);
        Assert.False(settings.IsNewModelSmartConfigMatched);
    }

    // ── Provider presets / models.dev catalog sync / config-source badges ────────────────────

    [Fact]
    public async Task ApplyProviderPreset_creates_new_provider_without_mutating_selected_one()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var fakeProviderService = new SmartStubProviderService();
        using var settings = CreateSettings(stack, fakeProviderService);

        // Select an existing saved provider and type an in-progress (unsaved) rename.
        var saved = new ProviderDto
        {
            ProviderId = "provider-openai",
            ProviderName = "My OpenAI",
            BaseUrl = "https://api.openai.com/v1",
            ApiType = "openai-responses",
            Enabled = true,
        };
        settings.SelectedManagedProvider = new ProviderRowViewModel(saved);
        settings.ProviderName = "My OpenAI (unsaved rename)";

        var preset = ProviderPresetCatalog.All.Single(p => p.Id == "deepseek");
        settings.ApplyProviderPreset(preset);

        // Editor now describes a brand-new provider built from the preset...
        Assert.Null(settings.SelectedManagedProvider);
        Assert.True(settings.IsCreatingNewProvider);
        Assert.Equal("deepseek", settings.SelectedProviderPresetId);
        Assert.Equal("DeepSeek", settings.ProviderName);
        Assert.Equal("https://api.deepseek.com", settings.ProviderBaseUrl);
        Assert.Equal("openai-chat-completions", settings.ProviderApiType);
        Assert.Contains("DeepSeek", settings.ProviderStatusText);

        // ...and the previously selected provider DTO was never mutated.
        Assert.Equal("My OpenAI", saved.ProviderName);
        Assert.Equal("https://api.openai.com/v1", saved.BaseUrl);
        Assert.Equal("openai-responses", saved.ApiType);

        // The preset list itself is exposed to the view and every preset is well-formed.
        Assert.NotEmpty(settings.ProviderPresets);
        Assert.All(settings.ProviderPresets, p =>
        {
            Assert.False(string.IsNullOrWhiteSpace(p.Id));
            Assert.False(string.IsNullOrWhiteSpace(p.Name));
            Assert.True(p.BaseUrl.StartsWith("http://", StringComparison.Ordinal)
                || p.BaseUrl.StartsWith("https://", StringComparison.Ordinal));
        });

        // NewManagedProvider clears the applied preset again.
        settings.NewManagedProvider();
        Assert.Null(settings.SelectedProviderPresetId);
        Assert.True(settings.IsCreatingNewProvider);
    }

    [Fact]
    public async Task RefreshModelsCatalogCommand_reports_success_and_failure_status()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var fakeProviderService = new SmartStubProviderService
        {
            CatalogRefresh = new ProviderRefreshModelsCatalogResult
            {
                Success = true,
                ProviderCount = 24,
                ModelCount = 320,
                FromCache = false,
            },
        };
        using var settings = CreateSettings(stack, fakeProviderService);

        await settings.RefreshModelsCatalogAsync(CancellationToken.None);
        Assert.Equal("已同步 models.dev 模型库（24 供应商 · 320 模型）", settings.ProviderStatusText);

        fakeProviderService.CatalogRefresh = new ProviderRefreshModelsCatalogResult
        {
            Success = true, FromCache = true, ProviderCount = 24, ModelCount = 320,
        };
        await settings.RefreshModelsCatalogAsync(CancellationToken.None);
        Assert.Equal("已校验 models.dev 模型库（已是最新）", settings.ProviderStatusText);

        fakeProviderService.CatalogRefresh = new ProviderRefreshModelsCatalogResult
        {
            Success = false,
            Message = "models.dev request failed: no DNS",
        };
        await settings.RefreshModelsCatalogAsync(CancellationToken.None);
        Assert.Equal("同步 models.dev 失败：models.dev request failed: no DNS", settings.ProviderStatusText);

        // The command went through the service exactly three times (force=true each time).
        Assert.Equal(3, fakeProviderService.RefreshCatalogCalls);
        Assert.All(fakeProviderService.RefreshForceValues, force => Assert.True(force));
    }

    [Fact]
    public async Task ModelsDev_config_source_renders_models_dev_badge_on_add_edit_and_fetched_rows()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        var fakeProviderService = new SmartStubProviderService();
        using var settings = CreateSettings(stack, fakeProviderService);
        settings.ProviderBaseUrl = "https://api.deepseek.com";
        settings.ProviderName = "DeepSeek";

        // Add Model: typing a models.dev-only model lights up the models.dev badge.
        settings.ToggleAddModelPanel();
        settings.NewModelId = "deepseek-v4-flash";
        await Task.Delay(50);
        Assert.True(settings.IsNewModelSmartConfigMatched);
        Assert.Equal("models.dev", settings.NewModelSmartConfigSource);
        Assert.Equal("已匹配到智能配置 (models.dev)", settings.NewModelSmartConfigLabel);
        Assert.Equal(1_048_576, int.Parse(settings.NewModelContextWindow));
        Assert.True(settings.NewModelSupportsVision);

        // Typing a builtin model keeps the generic badge.
        settings.NewModelId = "gpt-5.4";
        await Task.Delay(50);
        Assert.True(settings.IsNewModelSmartConfigMatched);
        Assert.Equal("builtin", settings.NewModelSmartConfigSource);
        Assert.Equal("已匹配到智能配置", settings.NewModelSmartConfigLabel);

        // Confirming the models.dev model propagates ConfigSource into the structured row.
        settings.NewModelId = "deepseek-v4-flash";
        await Task.Delay(50);
        await settings.ConfirmAddModelAsync();
        var row = Assert.Single(settings.SelectedProviderModelRows);
        Assert.Equal("deepseek-v4-flash", row.ModelId);
        Assert.True(row.MatchedSmartConfig);
        Assert.True(row.IsModelsDev);
        Assert.Equal("models.dev", row.SmartConfigChipLabel);

        // Live edit resolution sets the Edit badge label too.
        settings.BeginEditModelRow(row);
        row.EditModelId = "deepseek-v4-flash";
        await Task.Delay(50);
        Assert.True(row.EditMatchedSmartConfig);
        Assert.True(row.EditIsModelsDev);
        Assert.Equal("已匹配到智能配置 (models.dev)", row.EditSmartConfigLabel);

        // Fetched-model picker rows carry the source as well.
        await settings.FetchProviderModelsAsync();
        var fetched = settings.SelectableProviderModels.Single(m => m.ModelId == "deepseek-v4-flash");
        Assert.True(fetched.IsModelsDev);
        Assert.Equal("models.dev", fetched.SmartConfigChipLabel);
        var fetchedBuiltin = settings.SelectableProviderModels.Single(m => m.ModelId == "gpt-5.4");
        Assert.False(fetchedBuiltin.IsModelsDev);
        Assert.Equal("智能配置", fetchedBuiltin.SmartConfigChipLabel);
    }

    private static SettingsViewModel CreateSettings(MockStack stack, ISettingsProviderService provider) => new(
        stack.Host,
        stack.AuthModels,
        () => null,
        new SettingsFeatureServices { SettingsProvider = provider });

    private sealed class SmartStubProviderService : ISettingsProviderService
    {
        public ProviderRefreshModelsCatalogResult CatalogRefresh { get; set; } =
            new() { Success = true, ProviderCount = 1, ModelCount = 1 };

        public int RefreshCatalogCalls { get; private set; }

        public List<bool> RefreshForceValues { get; } = [];

        public string? LastBaseUrl { get; private set; }

        public string? LastProviderName { get; private set; }

        public Task<ProviderRefreshModelsCatalogResult> RefreshModelsCatalogAsync(bool force = true,
            CancellationToken ct = default)
        {
            RefreshCatalogCalls++;
            RefreshForceValues.Add(force);
            return Task.FromResult(CatalogRefresh);
        }

        public Task<SettingResult> GetSettingsAsync(string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new SettingResult());

        public Task<SettingResult> UpdateSettingsAsync(Dictionary<string, JsonElement> patch,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new SettingResult());

        public Task<UserInstructionsResult> GetUserInstructionsAsync(string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new UserInstructionsResult());

        public Task<UserInstructionsResult> SaveUserInstructionsAsync(string content,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new UserInstructionsResult());

        public Task<ProviderListResult> ListProvidersAsync(string? workspacePath = null,
            CancellationToken ct = default) =>
            Task.FromResult(new ProviderListResult());

        public Task<ProviderSaveResult> SaveProviderAsync(ProviderSaveParams provider,
            CancellationToken ct = default) =>
            Task.FromResult(new ProviderSaveResult());

        public Task<ProviderDeleteResult> DeleteProviderAsync(string providerId,
            CancellationToken ct = default) =>
            Task.FromResult(new ProviderDeleteResult { Deleted = providerId });

        public Task<ProviderSetEnabledResult> SetProviderEnabledAsync(string providerId, bool enabled,
            CancellationToken ct = default) =>
            Task.FromResult(new ProviderSetEnabledResult());

        public Task<ProviderTestResult> TestProviderConnectivityAsync(string providerId, string? modelId = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new ProviderTestResult { Success = true });

        public Task<ProviderListModelsResult> ListModelsAsync(ProviderListModelsParams parameters,
            CancellationToken ct = default) =>
            Task.FromResult(new ProviderListModelsResult
            {
                ProviderId = parameters.ProviderId,
                BaseUrl = parameters.BaseUrl ?? "https://api.example.com/v1",
                Models = ["gpt-5.4", "deepseek-v4-flash", "custom-model"],
                ModelDetails =
                [
                    new ProviderFetchedModelDto
                    {
                        ModelId = "gpt-5.4",
                        ContextWindow = 1_050_000,
                        SupportsVision = true,
                        MatchedSmartConfig = true,
                        MaxOutputTokens = 128_000,
                        ConfigSource = "builtin",
                    },
                    new ProviderFetchedModelDto
                    {
                        ModelId = "deepseek-v4-flash",
                        ContextWindow = 1_048_576,
                        SupportsVision = true,
                        MatchedSmartConfig = true,
                        MaxOutputTokens = 393_216,
                        ConfigSource = "models.dev",
                    },
                    new ProviderFetchedModelDto
                    {
                        ModelId = "custom-model",
                        ContextWindow = 65_536,
                        SupportsVision = false,
                        MatchedSmartConfig = false,
                    },
                ],
            });

        public Task<ProviderResolveModelConfigResult> ResolveModelConfigAsync(string modelId, string? apiType = null,
            string? baseUrl = null, string? providerName = null, CancellationToken ct = default)
        {
            LastBaseUrl = baseUrl;
            LastProviderName = providerName;
            if (modelId.Contains("gpt-5.4", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new ProviderResolveModelConfigResult
                {
                    ModelId = modelId,
                    MatchedSmartConfig = true,
                    MatchedPattern = @".*gpt-5\.4.*",
                    ContextWindow = 1_050_000,
                    SupportsVision = true,
                    MaxOutputTokens = 128_000,
                    ConfigSource = "builtin",
                });
            }

            if (modelId.Contains("deepseek-v4-flash", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new ProviderResolveModelConfigResult
                {
                    ModelId = modelId,
                    MatchedSmartConfig = true,
                    MatchedPattern = "models.dev:deepseek/deepseek-v4-flash",
                    ContextWindow = 1_048_576,
                    SupportsVision = true,
                    MaxOutputTokens = 393_216,
                    ConfigSource = "models.dev",
                    DisplayName = "DeepSeek V4 Flash",
                });
            }

            return Task.FromResult(new ProviderResolveModelConfigResult
            {
                ModelId = modelId,
                MatchedSmartConfig = false,
            });
        }
    }
}
