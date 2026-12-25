using Xunit;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

public sealed class M89PolishFixesTests
{
    [Theory]
    [InlineData("", "sess_abc", "新会话")]
    [InlineData("   ", "sess_abc", "新会话")]
    [InlineData("sess_abc", "sess_abc", "新会话")]
    [InlineData("sess_1b507438-853f-4", "other_id", "新会话")]
    [InlineData("Real conversation title", "sess_abc", "Real conversation title")]
    public void TaskItemViewModel_DisplayTitle_hides_placeholder_and_sess_ids(
        string rawTitle, string taskId, string expected)
    {
        var item = new TaskItemViewModel(new TaskItem(
            taskId, "proj_1", rawTitle, "idle", null, DateTimeOffset.UtcNow, false, false));

        Assert.Equal(expected, item.DisplayTitle);
        Assert.Equal(expected, item.ToString());
    }

    [Fact]
    public void ModelDescriptor_ToString_returns_DisplayName()
    {
        var model = new ModelDescriptor(
            "acme", "auto/deepseek-v4.1-flash", "Acme · auto/deepseek-v4.1-flash", null, true, true, "Acme");

        Assert.Equal("Acme · auto/deepseek-v4.1-flash", model.ToString());
    }

    [Fact]
    public void ComposerViewModel_ModelSearchQuery_preserves_SelectedModel_without_firing_RPC()
    {
        var composer = new ComposerViewModel();
        var modelA = new ModelDescriptor("p1", "m1", "Alpha Model", null, true, true, "Acme");
        var modelB = new ModelDescriptor("p2", "m2", "Beta Model", null, false, true, "OpenAI");

        composer.SetModels([modelA, modelB]);
        Assert.Equal(modelA, composer.SelectedModel);
        Assert.Equal("Alpha Model", composer.ModelLabel);

        var rpcFired = 0;
        composer.ModelSelected += _ => rpcFired++;

        composer.ModelSearchQuery = "Beta";
        Assert.Equal([modelB], composer.FilteredModels);
        Assert.Equal(modelA, composer.SelectedModel);
        Assert.Equal("Alpha Model", composer.ModelLabel);
        Assert.Equal(0, rpcFired);

        composer.ModelSearchQuery = "";
        Assert.Equal(2, composer.FilteredModels.Count);
        Assert.Equal(modelA, composer.SelectedModel);
        Assert.Equal("Alpha Model", composer.ModelLabel);
        Assert.Equal(0, rpcFired);
    }

    [Fact]
    public async Task TestManagedProviderAsync_returns_friendly_chinese_message_when_no_models()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        });

        using var settings = new SettingsViewModel(
            stack.Host,
            stack.AuthModels,
            () => null,
            new SettingsFeatureServices { SettingsProvider = new RpcSettingsProviderService(stack.Rpc) });

        var emptyProvider = new ProviderRowViewModel(new ProviderDto
        {
            ProviderId = "prov_empty",
            ProviderName = "Empty Provider",
            Enabled = true,
            BaseUrl = "https://example.com/v1",
            ApiType = "openai-chat-completions",
            Models = [],
        });

        await settings.TestManagedProviderAsync(emptyProvider);

        Assert.Equal("请先至少勾选或填写 1 个模型后再测试连通性", settings.ProviderStatusText);
    }

    [Fact]
    public async Task TestManagedProviderAsync_translates_provider_no_models_error()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions
        {
            Realtime = false,
            SeedMessages = 0,
            StreamChunks = 0,
            PromptPermissionOnFirstSend = false,
        });

        var wrapper = new NoModelsSettingsProviderService(new RpcSettingsProviderService(stack.Rpc));
        using var settings = new SettingsViewModel(
            stack.Host,
            stack.AuthModels,
            () => null,
            new SettingsFeatureServices { SettingsProvider = wrapper });

        var provider = new ProviderRowViewModel(new ProviderDto
        {
            ProviderId = "prov_one",
            ProviderName = "One Provider",
            Enabled = true,
            BaseUrl = "https://example.com/v1",
            ApiType = "openai-chat-completions",
            Models = [new ProviderModelDto { ModelId = "m1" }],
        });

        await settings.TestManagedProviderAsync(provider);

        Assert.Equal("请先至少勾选或填写 1 个模型后再测试连通性", settings.ProviderStatusText);
    }

    private sealed class NoModelsSettingsProviderService(ISettingsProviderService inner) : ISettingsProviderService
    {
        public Task<SettingResult> GetSettingsAsync(string? workspacePath = null, CancellationToken ct = default) =>
            inner.GetSettingsAsync(workspacePath, ct);
        public Task<SettingResult> UpdateSettingsAsync(Dictionary<string, System.Text.Json.JsonElement> patch, string? workspacePath = null, CancellationToken ct = default) =>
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
