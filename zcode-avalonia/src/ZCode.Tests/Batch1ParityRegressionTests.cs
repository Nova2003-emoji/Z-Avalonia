using Xunit;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

public sealed class Batch1ParityRegressionTests
{
    [Fact]
    public void ModelDisplayFormatter_HumanizeText_replaces_opaque_provider_ids_and_translates_reasoning_error()
    {
        const string opaqueId = "provider-08d86567d5c74652b6d7f4481da98a51";
        var catalog = new[]
        {
            new ModelDescriptor(opaqueId, "auto/deepseek-v4.1-flash", "MyGateway · auto/deepseek-v4.1-flash", null, true, true, "MyGateway"),
        };

        var raw = $"Reasoning level is required for {opaqueId}/auto/deepseek-v4.1-flash";
        var humanized = ModelDisplayFormatter.HumanizeText(raw, catalog);

        Assert.DoesNotContain(opaqueId, humanized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MyGateway · auto/deepseek-v4.1-flash", humanized, StringComparison.Ordinal);
        Assert.Contains("思考深度", humanized, StringComparison.Ordinal);

        // Without catalog, opaque prefix is stripped instead of leaking hex hash.
        var stripped = ModelDisplayFormatter.HumanizeText(raw);
        Assert.DoesNotContain(opaqueId, stripped, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("auto/deepseek-v4.1-flash", stripped, StringComparison.Ordinal);
    }

    [Fact]
    public void ContextPanelViewModel_formats_opaque_provider_id_via_catalog()
    {
        const string opaqueId = "provider-08d86567d5c74652b6d7f4481da98a51";
        var catalog = new[]
        {
            new ModelDescriptor(opaqueId, "auto/deepseek-v4.1-flash", "MyGateway · auto/deepseek-v4.1-flash", null, true, true, "MyGateway"),
        };
        var panel = new ContextPanelViewModel(context: null, () => "sess_1", modelCatalog: () => catalog);

        panel.Apply(new SessionContextCompositionResult
        {
            Composition = new ContextCompositionDto
            {
                Phase = "ready",
                EstimatedTokens = 1000,
                Model = new ContextCompositionModelDto
                {
                    ProviderId = opaqueId,
                    ModelId = "auto/deepseek-v4.1-flash",
                    ContextWindow = 200_000,
                },
            },
        });

        Assert.Equal("MyGateway · auto/deepseek-v4.1-flash", panel.ModelLabel);
    }

    [Fact]
    public void ComposerViewModel_cycles_and_reverts_reasoning_levels()
    {
        var composer = new ComposerViewModel();
        var events = new List<(string ModelId, string Level)>();
        composer.ReasoningLevelChanged += (m, lv) => events.Add((m.ModelId, lv));

        var model = new ModelDescriptor(
            "p1", "auto/deepseek-v4.1-flash", "DeepSeek", null, true, true, "P1",
            ReasoningLevels: ["disabled", "low", "high", "max"],
            CurrentReasoningLevel: "high");

        composer.SetModels([model]);
        Assert.True(composer.HasReasoningLevels);
        Assert.Equal("high", composer.SelectedReasoningLevel);
        Assert.Equal("高", composer.ReasoningLevelLabel);
        Assert.Empty(events); // programmatic SetModels must not fire RPC event

        composer.CycleReasoningLevel();
        Assert.Equal("max", composer.SelectedReasoningLevel);
        Assert.Equal("最大", composer.ReasoningLevelLabel);
        Assert.Single(events);
        Assert.Equal(("auto/deepseek-v4.1-flash", "max"), events[0]);

        composer.RevertReasoningLevel();
        Assert.Equal("high", composer.SelectedReasoningLevel);
        Assert.Single(events); // revert must not fire RPC event
    }

    [Fact]
    public async Task MainViewModel_LastError_automatically_humanizes_opaque_provider_ids()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        using var vm = new MainViewModel(
            new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions, stack.Interactions, stack.AuthModels),
            new FakePresenter());
        const string opaqueId = "provider-08d86567d5c74652b6d7f4481da98a51";
        vm.Composer.SetModels([
            new ModelDescriptor(opaqueId, "auto/deepseek-v4.1-flash", "MyGW · auto/deepseek-v4.1-flash", null, true, true, "MyGW"),
        ]);

        vm.LastError = $"Reasoning level is required for {opaqueId}/auto/deepseek-v4.1-flash";

        Assert.DoesNotContain(opaqueId, vm.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MyGW · auto/deepseek-v4.1-flash", vm.LastError, StringComparison.Ordinal);
        Assert.Contains("思考深度", vm.LastError, StringComparison.Ordinal);
    }
}
