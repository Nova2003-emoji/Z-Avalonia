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

        Assert.Equal(2, settings.SelectableProviderModels.Count);
        var gptSelectable = settings.SelectableProviderModels.Single(m => m.ModelId == "gpt-5.4");
        Assert.True(gptSelectable.MatchedSmartConfig);
        Assert.Equal(1_050_000, gptSelectable.ContextWindow);
        Assert.Equal("1.1M", gptSelectable.ContextWindowLabel);
        Assert.True(gptSelectable.SupportsVision);
        Assert.Contains("1 个已匹配智能配置", settings.ProviderModelListText);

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

    private sealed class SmartStubProviderService : ISettingsProviderService
    {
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
                Models = ["gpt-5.4", "custom-model"],
                ModelDetails =
                [
                    new ProviderFetchedModelDto
                    {
                        ModelId = "gpt-5.4",
                        ContextWindow = 1_050_000,
                        SupportsVision = true,
                        MatchedSmartConfig = true,
                        MaxOutputTokens = 128_000,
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
            CancellationToken ct = default)
        {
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
