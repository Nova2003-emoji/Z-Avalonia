using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.Mock;
using ZCode.Tests.Support;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;
using Xunit;

namespace ZCode.Tests;

/// <summary>Request/response contract tests for the M5.1 services and view models.</summary>
public sealed class FsSettingsProviderServiceTests
{
    private sealed class Harness : IAsyncDisposable
    {
        public required TestTransport Transport { get; init; }
        public required RpcClient Rpc { get; init; }

        public static async Task<Harness> CreateAsync(Func<string, string, string?> responder)
        {
            var transport = new TestTransport();
            transport.Responder = frame =>
            {
                var request = JsonSerializer.Deserialize(frame, ZCodeJson.Info<RpcRequestEnvelope>())!;
                return responder(request.Method, frame);
            };
            var rpc = new RpcClient(transport);
            await rpc.StartAsync();
            return new Harness { Transport = transport, Rpc = rpc };
        }

        public string[] Methods() =>
            Transport.SentFrames
                .Select(frame => JsonSerializer.Deserialize(frame, ZCodeJson.Info<RpcRequestEnvelope>())!.Method)
                .ToArray();

        public JsonElement Params(int index) =>
            JsonSerializer.Deserialize(Transport.SentFrames[index], ZCodeJson.Info<RpcRequestEnvelope>())!.Params!.Value;

        public ValueTask DisposeAsync() => Rpc.DisposeAsync();
    }

    private const string ListJson = """
        {"path":"/ws","relativePath":"","entries":[
          {"name":"src","path":"/ws/src","relativePath":"src","kind":"directory","size":0,"mtimeMs":1,"isSymlink":false},
          {"name":"README.md","path":"/ws/README.md","relativePath":"README.md","kind":"file","size":20,"mtimeMs":2,"isSymlink":false}
        ],"truncated":false}
        """;

    private const string ReadJson = """
        {"path":"/ws/README.md","relativePath":"README.md","content":"hello fs\n","offset":0,
         "bytesRead":9,"totalBytes":9,"truncated":false,"isBinary":false,"mtimeMs":2}
        """;

    [Fact]
    public async Task Fs_service_uses_the_contract_methods_and_surfaces_watch_events()
    {
        await using var harness = await Harness.CreateAsync((method, frame) => method switch
        {
            DomainProtocol.Methods.FsList => TestTransport.Respond(frame, ListJson),
            DomainProtocol.Methods.FsRead => TestTransport.Respond(frame, ReadJson),
            DomainProtocol.Methods.FsWrite => TestTransport.Respond(frame,
                """{"path":"/ws/a.txt","relativePath":"a.txt","bytesWritten":5,"mtimeMs":3}"""),
            DomainProtocol.Methods.FsSearch => TestTransport.Respond(frame,
                """{"items":[{"path":"/ws/README.md","relativePath":"README.md","line":1,"preview":"hello fs"}],"truncated":false,"query":"hello","mode":"content"}"""),
            DomainProtocol.Methods.FsWatch => TestTransport.Respond(frame,
                """{"watchId":"fw-1","path":"/ws","recursive":true}"""),
            DomainProtocol.Methods.FsUnwatch => TestTransport.Respond(frame, """{"ok":true}"""),
            _ => null,
        });

        var fs = new RpcFsService(harness.Rpc);
        FsChange? change = null;
        fs.Changed += value => change = value;

        var listed = await fs.ListAsync("/ws", 1, "/ws");
        Assert.Equal(2, listed.Entries.Length);
        Assert.Equal("directory", listed.Entries[0].Kind);

        var read = await fs.ReadAsync("README.md", workspacePath: "/ws");
        Assert.Equal("hello fs\n", read.Content);
        Assert.False(read.IsBinary);

        var written = await fs.WriteAsync("a.txt", "hello", "/ws");
        Assert.Equal(5, written.BytesWritten);

        var search = await fs.SearchAsync("hello", "content", workspacePath: "/ws");
        Assert.Single(search.Items);
        Assert.Equal(1, search.Items[0].Line);

        var watch = await fs.WatchAsync(recursive: true, workspacePath: "/ws");
        Assert.Equal("fw-1", watch.WatchId);
        await fs.UnwatchAsync(watch.WatchId);

        harness.Transport.Push("""
            {"jsonrpc":"2.0","method":"evt.fs.changed","params":{"watchId":"fw-1","dirPath":"/ws","changedPath":"/ws/a.txt","paths":["/ws/a.txt"]}}
            """);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (change is null && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.NotNull(change);
        Assert.Equal("fw-1", change!.WatchId);
        Assert.Equal("/ws/a.txt", change.ChangedPath);
        Assert.Equal("/ws", harness.Params(0).GetProperty("workspacePath").GetString());

        var methods = harness.Methods();
        Assert.Equal([
            DomainProtocol.Methods.FsList,
            DomainProtocol.Methods.FsRead,
            DomainProtocol.Methods.FsWrite,
            DomainProtocol.Methods.FsSearch,
            DomainProtocol.Methods.FsWatch,
            DomainProtocol.Methods.FsUnwatch,
        ], methods);
        fs.Dispose();
    }

    [Fact]
    public async Task Settings_provider_service_sends_typed_payloads()
    {
        await using var harness = await Harness.CreateAsync((method, frame) => method switch
        {
            DomainProtocol.Methods.SettingGet => TestTransport.Respond(frame,
                """{"settings":{"replyLanguage":"zh-CN"},"revision":4}"""),
            DomainProtocol.Methods.SettingUpdate => TestTransport.Respond(frame,
                """{"settings":{"replyLanguage":"en-US"},"revision":5}"""),
            DomainProtocol.Methods.SettingGetUserInstructions => TestTransport.Respond(frame,
                """{"content":"be nice","path":"/home/.zcode/AGENTS.md","exists":true}"""),
            DomainProtocol.Methods.SettingSaveUserInstructions => TestTransport.Respond(frame,
                """{"content":"be nicer","path":"/home/.zcode/AGENTS.md","exists":true}"""),
            DomainProtocol.Methods.ProviderList => TestTransport.Respond(frame,
                """{"providers":[{"providerId":"p1","providerName":"P1","enabled":true,"baseUrl":"https://x","apiType":"openai-chat-completions","hasApiKey":true,"models":[{"modelId":"m1","displayName":"m1","enabled":true,"contextWindow":64000}]}],"revision":2,"defaultProviderId":"p1"}"""),
            DomainProtocol.Methods.ProviderSave => TestTransport.Respond(frame,
                """{"provider":{"providerId":"p1","providerName":"P1","enabled":true,"baseUrl":"https://x","apiType":"openai-chat-completions","hasApiKey":true,"models":[]},"revision":3}"""),
            DomainProtocol.Methods.ProviderSetEnabled => TestTransport.Respond(frame,
                """{"provider":{"providerId":"p1","providerName":"P1","enabled":false,"baseUrl":"https://x","apiType":"openai-chat-completions","hasApiKey":true,"models":[]},"revision":4}"""),
            DomainProtocol.Methods.ProviderDelete => TestTransport.Respond(frame,
                """{"deleted":"p1","revision":5}"""),
            DomainProtocol.Methods.ProviderTestConnectivity => TestTransport.Respond(frame,
                """{"success":true,"message":"ok"}"""),
            _ => null,
        });

        var service = new RpcSettingsProviderService(harness.Rpc);
        var settings = await service.GetSettingsAsync();
        Assert.Equal("zh-CN", settings.Settings.GetProperty("replyLanguage").GetString());

        var patch = new Dictionary<string, JsonElement>
        {
            ["replyLanguage"] = JsonDocument.Parse("\"en-US\"").RootElement.Clone(),
        };
        var updated = await service.UpdateSettingsAsync(patch);
        Assert.Equal(5, updated.Revision);

        var instructions = await service.GetUserInstructionsAsync();
        Assert.Equal("be nice", instructions.Content);
        Assert.True(instructions.Exists);
        var saved = await service.SaveUserInstructionsAsync("be nicer");
        Assert.Equal("be nicer", saved.Content);

        var providers = await service.ListProvidersAsync();
        Assert.Equal("p1", providers.Providers[0].ProviderId);
        Assert.Equal(64000, providers.Providers[0].Models[0].ContextWindow);
        Assert.Equal("p1", providers.DefaultProviderId);

        var save = await service.SaveProviderAsync(new ProviderSaveParams
        {
            ProviderId = "p1",
            ProviderName = "P1",
            BaseUrl = "https://x",
            ApiKey = string.Join("-", "e2e", "key"),
            Models = [new ProviderModelInput { ModelId = "m1", ContextWindow = 64000 }],
        });
        Assert.True(save.Provider.HasApiKey);

        var disabled = await service.SetProviderEnabledAsync("p1", false);
        Assert.False(disabled.Provider.Enabled);
        await service.DeleteProviderAsync("p1");
        var test = await service.TestProviderConnectivityAsync("p1", "m1");
        Assert.True(test.Success);

        var methods = harness.Methods();
        Assert.Contains(DomainProtocol.Methods.SettingGet, methods);
        Assert.Contains(DomainProtocol.Methods.SettingSaveUserInstructions, methods);
        Assert.Contains(DomainProtocol.Methods.ProviderTestConnectivity, methods);
        var saveParams = harness.Params(Array.IndexOf(methods, DomainProtocol.Methods.ProviderSave));
        Assert.Equal("m1", saveParams.GetProperty("models")[0].GetProperty("modelId").GetString());
        Assert.True(saveParams.GetProperty("apiKey").GetString()!.Length > 0);
    }

    [Fact]
    public async Task File_tree_view_model_loads_reads_saves_and_searches()
    {
        var listCalls = 0;
        await using var harness = await Harness.CreateAsync((method, frame) => method switch
        {
            DomainProtocol.Methods.FsList => ++listCalls == 1
                ? TestTransport.Respond(frame, ListJson)
                : TestTransport.Respond(frame, ListJson),
            DomainProtocol.Methods.FsRead => TestTransport.Respond(frame, ReadJson),
            DomainProtocol.Methods.FsWrite => TestTransport.Respond(frame,
                """{"path":"/ws/README.md","relativePath":"README.md","bytesWritten":21,"mtimeMs":3}"""),
            DomainProtocol.Methods.FsSearch => TestTransport.Respond(frame,
                """{"items":[{"path":"/ws/README.md","relativePath":"README.md","line":1,"preview":"hello"}],"truncated":false,"query":"hello","mode":"content"}"""),
            DomainProtocol.Methods.FsWatch => TestTransport.Respond(frame,
                """{"watchId":"fw-9","path":"/ws","recursive":true}"""),
            DomainProtocol.Methods.FsUnwatch => TestTransport.Respond(frame, """{"ok":true}"""),
            _ => null,
        });

        using var fs = new RpcFsService(harness.Rpc);
        using var files = new FileTreeViewModel(fs, () => "/ws");
        await files.LoadAsync();

        Assert.True(files.HasWorkspace);
        Assert.Equal(2, files.Entries.Count);
        Assert.Equal(1, listCalls);

        await files.OpenAsync(files.Entries[1]);
        Assert.Equal("README.md", files.SelectedFilePath);
        Assert.Equal("hello fs\n", files.PreviewText);
        Assert.False(files.IsDirty);

        files.PreviewText = "changed\n";
        Assert.True(files.IsDirty);
        await files.SaveAsync();
        Assert.Contains("已保存", files.StatusText);

        files.SearchQuery = "hello";
        await files.SearchAsync();
        Assert.Single(files.SearchResults);
        Assert.True(files.HasSearchResults);

        // Live refresh: evt.fs.changed for the current directory re-lists.
        harness.Transport.Push("""
            {"jsonrpc":"2.0","method":"evt.fs.changed","params":{"watchId":"fw-9","dirPath":"/ws","changedPath":"/ws/README.md","paths":["/ws/README.md"]}}
            """);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (listCalls < 3 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(listCalls >= 3, $"expected a watcher refresh, saw {listCalls} list calls");
    }

    [Fact]
    public async Task Settings_view_model_drives_user_instructions_and_provider_commands()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        await using var harness = await Harness.CreateAsync((method, frame) => method switch
        {
            DomainProtocol.Methods.SettingGet => TestTransport.Respond(frame,
                """{"settings":{"replyLanguage":"zh-CN"},"revision":1}"""),
            DomainProtocol.Methods.SettingUpdate => TestTransport.Respond(frame,
                """{"settings":{"replyLanguage":"zh-CN","theme":"dark"},"revision":2}"""),
            DomainProtocol.Methods.SettingGetUserInstructions => TestTransport.Respond(frame,
                """{"content":"旧指令","path":"/home/.zcode/AGENTS.md","exists":true}"""),
            DomainProtocol.Methods.SettingSaveUserInstructions => TestTransport.Respond(frame,
                """{"content":"新指令","path":"/home/.zcode/AGENTS.md","exists":true}"""),
            DomainProtocol.Methods.ProviderList => TestTransport.Respond(frame,
                """{"providers":[{"providerId":"p1","providerName":"P1","enabled":true,"baseUrl":"https://x","apiType":"openai-chat-completions","hasApiKey":true,"models":[{"modelId":"m1","displayName":"m1","enabled":true,"contextWindow":64000}]}],"revision":2}"""),
            DomainProtocol.Methods.ProviderSave => TestTransport.Respond(frame,
                """{"provider":{"providerId":"p1","providerName":"Saved","enabled":true,"baseUrl":"https://y","apiType":"openai-chat-completions","hasApiKey":true,"models":[{"modelId":"m2","displayName":"m2","enabled":true,"contextWindow":0}]},"revision":3}"""),
            DomainProtocol.Methods.ProviderSetEnabled => TestTransport.Respond(frame,
                """{"provider":{"providerId":"p1","providerName":"Saved","enabled":false,"baseUrl":"https://y","apiType":"openai-chat-completions","hasApiKey":true,"models":[]},"revision":4}"""),
            DomainProtocol.Methods.ProviderDelete => TestTransport.Respond(frame,
                """{"deleted":"p1","revision":5}"""),
            DomainProtocol.Methods.ProviderTestConnectivity => TestTransport.Respond(frame,
                """{"success":false,"message":"no route"}"""),
            _ => null,
        });

        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => "sess-1",
            new SettingsFeatureServices(SettingsProvider: new RpcSettingsProviderService(harness.Rpc)));

        await settings.LoadGeneralSettingsAsync();
        Assert.Contains("设置已加载", settings.SettingsStatusText);
        Assert.Contains("zh-CN", settings.GeneralSettingsText);

        await settings.LoadUserInstructionsAsync();
        Assert.Equal("旧指令", settings.UserInstructions);
        settings.UserInstructions = "新指令";
        await settings.SaveUserInstructionsAsync();
        Assert.Contains("已保存", settings.UserInstructionsStatus);

        await settings.LoadManagedProvidersAsync();
        Assert.Single(settings.ManagedProviders);
        settings.SelectedManagedProvider = settings.ManagedProviders[0];
        Assert.Equal("P1", settings.ProviderName);
        Assert.Equal("https://x", settings.ProviderBaseUrl);

        settings.ProviderName = "Saved";
        settings.ProviderBaseUrl = "https://y";
        settings.ProviderModelId = "m2";
        await settings.SaveManagedProviderAsync();
        var saved = settings.ManagedProviders.FirstOrDefault(provider => provider.ProviderId == "p1");
        Assert.NotNull(saved);
        Assert.True(saved!.HasApiKey);
        Assert.Contains("已保存", settings.ProviderStatusText);

        await settings.TestManagedProviderAsync(saved);
        Assert.Contains("连通性失败", settings.ProviderStatusText);
        await settings.ToggleManagedProviderAsync(saved);
        Assert.False(saved.Enabled);
        await settings.DeleteManagedProviderAsync(saved);
        Assert.Contains("已删除", settings.ProviderStatusText);
    }

    [Fact]
    public async Task FetchProviderModels_does_not_auto_add_first_model_and_supports_multiselect()
    {
        await using var stack = await MockStack.CreateAsync(new MockHostOptions { Realtime = false });
        await using var harness = await Harness.CreateAsync((method, frame) => method switch
        {
            DomainProtocol.Methods.ProviderListModels => TestTransport.Respond(frame,
                """{"baseUrl":"https://api.example.com/v1","models":["auto/auto","deepseek-v4","gpt-5","claude-4"]}"""),
            _ => null,
        });

        using var settings = new SettingsViewModel(stack.Host, stack.AuthModels, () => "sess-1",
            new SettingsFeatureServices(SettingsProvider: new RpcSettingsProviderService(harness.Rpc)));

        settings.ProviderBaseUrl = "https://api.example.com/v1";
        settings.ProviderModelId = string.Empty;

        await settings.FetchProviderModelsAsync();

        // Must NOT auto-fill result.Models[0] (auto/auto)
        Assert.Equal(string.Empty, settings.ProviderModelId);
        Assert.Equal(4, settings.SelectableProviderModels.Count);
        Assert.All(settings.SelectableProviderModels, m => Assert.False(m.IsSelected));

        // Multi-select toggles update ProviderModelId cleanly
        settings.SelectableProviderModels[1].IsSelected = true;
        settings.SelectableProviderModels[3].IsSelected = true;
        Assert.Equal("deepseek-v4, claude-4", settings.ProviderModelId);

        settings.SelectableProviderModels[1].IsSelected = false;
        Assert.Equal("claude-4", settings.ProviderModelId);

        // Search filter + select all filtered
        settings.ProviderModelSearchQuery = "gpt";
        Assert.Single(settings.FilteredProviderModels);
        settings.SelectAllFilteredProviderModels();
        Assert.Equal("claude-4, gpt-5", settings.ProviderModelId);

        // Clear all selected
        settings.ClearSelectedProviderModels();
        Assert.Equal(string.Empty, settings.ProviderModelId);
        Assert.All(settings.SelectableProviderModels, m => Assert.False(m.IsSelected));
    }
}
