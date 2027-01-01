using System.Net;
using System.Net.Http;
using Avalonia.Controls;
using Xunit;
using ZCode.Controls.Preview;
using ZCode.Domain.Models;
using ZCode.Domain.Preview;
using ZCode.Domain.Rpc;
using ZCode.Services.Preview;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

public sealed class HtmlPreviewTests
{
    [Fact]
    public async Task LocalPreviewStaticServer_LazyStarts_ServesDiskAndMemoryOverride_AndEnforcesSecurity()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "zcode-html-preview-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var subDir = Path.Combine(tempRoot, "sub");
        Directory.CreateDirectory(subDir);
        var outsideFile = Path.Combine(Path.GetTempPath(), "zcode-outside-" + Guid.NewGuid().ToString("N") + ".txt");

        try
        {
            await File.WriteAllTextAsync(Path.Combine(subDir, "index.html"), "<html><body>disk-html</body></html>");
            await File.WriteAllTextAsync(Path.Combine(subDir, "style.css"), "body { color: red; }");
            await File.WriteAllTextAsync(outsideFile, "secret");

            await using var server = new LocalPreviewStaticServer();
            Assert.False(server.IsRunning);

            // 1. Disk serve with scripts disabled -> CSP must contain script-src 'none'
            var diskDoc = new HtmlPreviewDocument(tempRoot, "sub/index.html", null, AllowJavaScript: false, IsDarkTheme: true, Revision: 1);
            var url = server.Publish(diskDoc);
            Assert.True(server.IsRunning);
            Assert.True(server.IsPreviewOrigin(url));
            Assert.False(server.IsPreviewOrigin(new Uri("https://example.com/")));

            using var http = new HttpClient();
            using (var resp = await http.GetAsync(url))
            {
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Contains("disk-html", await resp.Content.ReadAsStringAsync());
                Assert.True(resp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
                Assert.Contains("script-src 'none'", string.Join(';', cspValues));
            }

            // 2. Sibling relative asset resolves from workspace disk
            var cssUrl = new Uri(url, "style.css");
            using (var cssResp = await http.GetAsync(cssUrl))
            {
                Assert.Equal(HttpStatusCode.OK, cssResp.StatusCode);
                Assert.Contains("color: red", await cssResp.Content.ReadAsStringAsync());
                Assert.Equal("text/css", cssResp.Content.Headers.ContentType?.MediaType);
            }

            // 3. In-memory override serves unsaved buffer & allows scripts when toggled on
            var dirtyDoc = diskDoc with { InMemoryHtml = "<html><body>unsaved-edit</body></html>", AllowJavaScript = true, Revision = 2, PreferInMemory = true };
            var dirtyUrl = server.Publish(dirtyDoc);
            using (var dirtyResp = await http.GetAsync(dirtyUrl))
            {
                Assert.Equal(HttpStatusCode.OK, dirtyResp.StatusCode);
                Assert.Contains("unsaved-edit", await dirtyResp.Content.ReadAsStringAsync());
                Assert.True(dirtyResp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
                Assert.DoesNotContain("script-src 'none'", string.Join(';', cspValues));
            }

            // 4. Wrong token is rejected with 403
            var wrongTokenUrl = new Uri($"http://127.0.0.1:{url.Port}/wrongtoken/sub/index.html");
            using (var forbiddenResp = await http.GetAsync(wrongTokenUrl))
            {
                Assert.Equal(HttpStatusCode.Forbidden, forbiddenResp.StatusCode);
            }

            // 5. Path traversal is rejected with 403
            var tokenSegment = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)[0];
            var traversalUrl = new Uri($"http://127.0.0.1:{url.Port}/{tokenSegment}/..%2f{Path.GetFileName(outsideFile)}");
            using (var traversalResp = await http.GetAsync(traversalUrl))
            {
                Assert.Equal(HttpStatusCode.Forbidden, traversalResp.StatusCode);
            }

            // 6. Stopping releases listener cleanly
            await server.StopAsync();
            Assert.False(server.IsRunning);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
            try { File.Delete(outsideFile); } catch { }
        }
    }

    [Fact]
    public void OpenFileTabViewModel_HtmlAndMarkdownPreviewModes_WorkCleanly()
    {
        var tree = new FileTreeViewModel(null, () => "C:/workspace", new ImmediateTestDispatcher());

        var htmlTab = new OpenFileTabViewModel(tree, "reports/demo.html");
        Assert.Equal(FilePreviewKind.Html, htmlTab.PreviewKind);
        Assert.True(htmlTab.IsHtmlFile);
        Assert.False(htmlTab.IsMarkdownFile);
        Assert.True(htmlTab.CanPreview);
        Assert.True(htmlTab.CanPreviewHtml);
        Assert.True(htmlTab.ShowHtmlPreview);
        Assert.False(htmlTab.ShowMarkdownPreview);
        Assert.False(htmlTab.ShowCodeEditor);
        Assert.Equal("C:/workspace", htmlTab.WorkspaceRoot);
        Assert.True(htmlTab.AllowHtmlScripts);
        Assert.Equal("JS", htmlTab.HtmlScriptsLabel);

        var rev0 = htmlTab.PreviewRevision;
        htmlTab.ToggleHtmlScripts();
        Assert.False(htmlTab.AllowHtmlScripts);
        Assert.Equal("No-JS", htmlTab.HtmlScriptsLabel);
        Assert.True(htmlTab.PreviewRevision > rev0);

        htmlTab.SwitchToSource();
        Assert.True(htmlTab.IsSourceMode);
        Assert.False(htmlTab.ShowHtmlPreview);
        Assert.True(htmlTab.ShowCodeEditor);

        var revBeforePreview = htmlTab.PreviewRevision;
        htmlTab.SwitchToPreview();
        Assert.True(htmlTab.ShowHtmlPreview);
        Assert.False(htmlTab.ShowCodeEditor);
        Assert.True(htmlTab.PreviewRevision > revBeforePreview);

        // Regression check: Markdown tabs keep existing behavior
        var mdTab = new OpenFileTabViewModel(tree, "README.md");
        Assert.Equal(FilePreviewKind.Markdown, mdTab.PreviewKind);
        Assert.True(mdTab.IsMarkdownFile);
        Assert.True(mdTab.IsMarkdownPreview);
        Assert.True(mdTab.ShowMarkdownPreview);
        Assert.False(mdTab.ShowHtmlPreview);
        Assert.False(mdTab.CanPreviewHtml);

        // Regular code file has no preview
        var csTab = new OpenFileTabViewModel(tree, "src/Program.cs");
        Assert.Equal(FilePreviewKind.None, csTab.PreviewKind);
        Assert.False(csTab.CanPreview);
        Assert.True(csTab.ShowCodeEditor);
    }

    [Fact]
    public async Task HtmlPreviewLeaseManager_PoolsSingleton_SupportsSwappableEngines_AndRecyclesAfterIdleTtl()
    {
        var server = new LocalPreviewStaticServer();
        var primaryFactory = new FakePreviewBackendFactory("fake-primary", HtmlPreviewEnginePreference.NativeWebView, priority: 100);
        var liteFactory = new FakePreviewBackendFactory("fake-litehtml", HtmlPreviewEnginePreference.LiteHtml, priority: 200);

        await using var manager = new HtmlPreviewLeaseManager(
            server,
            openExternalUrl: _ => Task.CompletedTask,
            idleRecycleDelay: TimeSpan.FromMilliseconds(60),
            postToUi: action => action(),
            factories: [primaryFactory]);

        // Zero allocation before first activation
        Assert.False(manager.HasActiveBackend);
        Assert.False(server.IsRunning);
        Assert.Equal(0, primaryFactory.CreateCount);

        var host1 = new FakePreviewSlot();
        var host2 = new FakePreviewSlot();
        var doc1 = new HtmlPreviewDocument(null, "a.html", "<h1>A</h1>", true, false, 1);
        var doc2 = new HtmlPreviewDocument(null, "b.html", "<h1>B</h1>", true, true, 2);

        await manager.ActivateAsync(host1, doc1);
        Assert.True(manager.HasActiveBackend);
        Assert.Equal("fake-primary", manager.ActiveEngineId);
        Assert.Equal(1, primaryFactory.CreateCount);
        Assert.True(server.IsRunning);
        Assert.NotNull(host1.SlotContent);

        // Switching to a second HTML host reuses the single pooled backend
        await manager.ActivateAsync(host2, doc2);
        Assert.Equal(1, primaryFactory.CreateCount);
        Assert.Null(host1.SlotContent);
        Assert.NotNull(host2.SlotContent);
        Assert.Equal(2, primaryFactory.LastInstance!.LoadCount);

        // Registering a higher-priority engine + switching preference swaps engine cleanly
        manager.RegisterFactory(liteFactory);
        manager.EnginePreference = HtmlPreviewEnginePreference.LiteHtml;
        await Task.Delay(30);
        Assert.False(manager.HasActiveBackend);
        Assert.True(primaryFactory.LastInstance.Disposed);

        await manager.ActivateAsync(host2, doc2);
        Assert.Equal("fake-litehtml", manager.ActiveEngineId);
        Assert.Equal(1, liteFactory.CreateCount);

        // Deactivating unloads immediately and disposes + stops server after idle TTL
        manager.Deactivate(host2);
        Assert.Equal(1, liteFactory.LastInstance!.UnloadCount);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (manager.HasActiveBackend && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.False(manager.HasActiveBackend);
        Assert.True(liteFactory.LastInstance.Disposed);
        Assert.False(server.IsRunning);
        Assert.Null(host2.SlotContent);
    }

    [Fact]
    public async Task LocalPreviewStaticServer_AllowCdnScripts_TogglesCspAndPreservesNoJsSandbox()
    {
        await using var server = new LocalPreviewStaticServer();
        Assert.False(server.AllowCdnScripts);

        var interactiveDoc = new HtmlPreviewDocument(
            null, "demo.html", "<html><body>hello</body></html>",
            AllowJavaScript: true, IsDarkTheme: false, Revision: 1, PreferInMemory: true);
        var url = server.Publish(interactiveDoc);

        using var http = new HttpClient();

        // 1. Default (plugin disabled / vanilla): strict local-only script-src/connect-src (no https: in script-src/connect-src)
        using (var resp = await http.GetAsync(url))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var csp = string.Join(';', resp.Headers.GetValues("Content-Security-Policy"));
            Assert.DoesNotContain("script-src", csp, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("connect-src", csp, StringComparison.OrdinalIgnoreCase);
        }

        // 2. AllowCdnScripts enabled: permits https: in script-src and connect-src
        server.AllowCdnScripts = true;
        using (var resp = await http.GetAsync(url))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var csp = string.Join(';', resp.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("script-src 'self' data: blob: 'unsafe-inline' 'unsafe-eval' https:", csp);
            Assert.Contains("connect-src 'self' data: blob: https:", csp);
        }

        // 3. Script-free document still enforces script-src 'none' even when AllowCdnScripts is true
        var noJsUrl = server.Publish(interactiveDoc with { AllowJavaScript = false, Revision = 2 });
        using (var resp = await http.GetAsync(noJsUrl))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var csp = string.Join(';', resp.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("script-src 'none'", csp);
        }

        // 4. Disabling AllowCdnScripts immediately reverts to strict local-only CSP
        server.AllowCdnScripts = false;
        var revertedUrl = server.Publish(interactiveDoc with { AllowJavaScript = true, Revision = 3 });
        using (var resp = await http.GetAsync(revertedUrl))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var csp = string.Join(';', resp.Headers.GetValues("Content-Security-Policy"));
            Assert.DoesNotContain("script-src", csp, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("connect-src", csp, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("http://localhost:5173")]
    [InlineData("http://localhost:3000/dashboard?tab=1")]
    [InlineData("http://localhost")]
    [InlineData("http://127.0.0.1:8080/app")]
    [InlineData("http://[::1]:5173/")]
    [InlineData("https://localhost:8443/secure")]
    public void HtmlPreviewSecurity_LoopbackDevServerUrl_AcceptsValidLoopbackUrls(string url)
    {
        var ok = HtmlPreviewSecurity.TryValidateLoopbackDevServerUrl(url, out var normalized, out var error);
        Assert.True(ok, $"Expected valid loopback URL '{url}', got error: {error}");
        Assert.NotNull(normalized);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("https://example.com")]
    [InlineData("http://evil.localhost.example.com:5173")]
    [InlineData("http://192.168.1.25:3000")]
    [InlineData("http://0.0.0.0:5173")]
    [InlineData("http://localhost@example.com:5173")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,<h1>hi</h1>")]
    [InlineData("https://127.0.0.1:8443")]
    public void HtmlPreviewSecurity_LoopbackDevServerUrl_RejectsNonLoopbackOrUnsafeUrls(string url)
    {
        var ok = HtmlPreviewSecurity.TryValidateLoopbackDevServerUrl(url, out var normalized, out var error);
        Assert.False(ok, $"Expected '{url}' to be rejected.");
        Assert.Null(normalized);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void HtmlPreviewConsoleErrorBuffer_ParsesRingBuffers_AndFormatsForAgentComposer()
    {
        var buffer = new HtmlPreviewConsoleErrorBuffer(maxEntries: 50);

        // Unrelated or malformed messages are ignored safely.
        Assert.False(buffer.TryParseAndAdd(null, out _));
        Assert.False(buffer.TryParseAndAdd("not-json", out _));
        Assert.False(buffer.TryParseAndAdd("{\"other\":123}", out _));
        Assert.False(buffer.TryParseAndAdd("{\"__zcode_preview_err\":false,\"message\":\"skip\"}", out _));
        Assert.Equal(0, buffer.Count);

        // Direct JSON payload parses cleanly.
        var raw1 = "{\"__zcode_preview_err\":true,\"kind\":\"error\",\"message\":\"TypeError: x is undefined\",\"source\":\"app.js\",\"line\":42}";
        Assert.True(buffer.TryParseAndAdd(raw1, out var parsed1));
        Assert.NotNull(parsed1);
        Assert.Equal("error", parsed1!.Kind);
        Assert.Equal("TypeError: x is undefined", parsed1.Message);
        Assert.Equal("app.js", parsed1.Source);
        Assert.Equal(42, parsed1.Line);

        // JSON-string-wrapped payload (as emitted by some WebView adapters) also parses cleanly.
        var raw2 = "\"{\\\"__zcode_preview_err\\\":true,\\\"kind\\\":\\\"console.error\\\",\\\"message\\\":\\\"Hydration failed\\\"}\"";
        Assert.True(buffer.TryParseAndAdd(raw2, out var parsed2));
        Assert.NotNull(parsed2);
        Assert.Equal("console.error", parsed2!.Kind);
        Assert.Equal("Hydration failed", parsed2.Message);

        // Prompt formatting includes target, count, kind, source:line, and message.
        var formatted = HtmlPreviewConsoleErrorBuffer.FormatForAgentPrompt(buffer.Snapshot(), "http://localhost:5173/");
        Assert.Contains("http://localhost:5173/", formatted);
        Assert.Contains("2", formatted);
        Assert.Contains("[error] (app.js:42) TypeError: x is undefined", formatted);
        Assert.Contains("[console.error] Hydration failed", formatted);

        // Ring buffer caps strictly at 50 entries, keeping the newest errors.
        for (var i = 1; i <= 60; i++)
        {
            buffer.Add(new HtmlPreviewConsoleError("console.error", $"err-{i}", null, null, DateTimeOffset.UtcNow));
        }
        Assert.Equal(50, buffer.Count);
        var snap = buffer.Snapshot();
        Assert.Equal("err-11", snap[0].Message);
        Assert.Equal("err-60", snap[^1].Message);
    }

    [Fact]
    public async Task HtmlPreviewLeaseManager_StudioConfig_ErrorCapture_AndDevServerLoopbackGuardrail()
    {
        var server = new LocalPreviewStaticServer();
        var factory = new FakePreviewBackendFactory("fake-primary", HtmlPreviewEnginePreference.NativeWebView, priority: 100);
        await using var manager = new HtmlPreviewLeaseManager(
            server,
            openExternalUrl: _ => Task.CompletedTask,
            idleRecycleDelay: TimeSpan.FromSeconds(20),
            postToUi: action => action(),
            factories: [factory]);

        var host = new FakePreviewSlot();
        var observedCounts = new List<int>();
        manager.ConsoleErrorsChanged += errs => observedCounts.Add(errs.Count);

        // 1. Default vanilla state: zero error capture, local-only CSP.
        Assert.False(manager.CaptureConsoleErrors);
        Assert.False(manager.AllowCdnScripts);

        // 2. Apply active Web Preview Studio config.
        manager.ApplyStudioConfig(true, new WebPreviewStudioConfig
        {
            EnginePreference = WebPreviewStudioConfig.EngineNativeWebView,
            IdleRecycleSeconds = 45,
            AllowCdnScripts = true,
            CaptureConsoleErrors = true,
            DefaultDevServerUrl = "http://localhost:5173",
        });
        Assert.Equal(TimeSpan.FromSeconds(45), manager.IdleRecycleDelay);
        Assert.True(manager.AllowCdnScripts);
        Assert.True(manager.CaptureConsoleErrors);

        // 3. Activate Dev Server mode with valid loopback URL (must NOT start LocalPreviewStaticServer).
        var devDoc = new HtmlPreviewDocument(
            null, "http://localhost:5173/", null,
            AllowJavaScript: true, IsDarkTheme: true, Revision: 1,
            DirectUrl: new Uri("http://localhost:5173/"));
        await manager.ActivateAsync(host, devDoc);
        Assert.False(server.IsRunning);
        Assert.True(factory.LastInstance!.CaptureConsoleErrors);
        Assert.Equal(new Uri("http://localhost:5173/"), factory.LastInstance.LastLoadedUri);

        // Same-origin loopback navigation is permitted; external navigation is blocked.
        Assert.True(factory.LastContext!.IsAllowedNavigation(new Uri("http://localhost:5173/about")));
        Assert.False(factory.LastContext.IsAllowedNavigation(new Uri("https://example.com/")));
        Assert.False(factory.LastContext.IsAllowedNavigation(new Uri("http://localhost:9999/")));

        // 4. Console error capture flows through manager and clears on reload/re-activation.
        factory.LastInstance.EmitConsoleError(new HtmlPreviewConsoleError("error", "Boom", "main.tsx", 9, DateTimeOffset.UtcNow));
        Assert.Equal(1, manager.CapturedConsoleErrorCount);
        Assert.Contains(1, observedCounts);

        await manager.ActivateAsync(host, devDoc with { Revision = 2 });
        Assert.Equal(0, manager.CapturedConsoleErrorCount);

        // 5. Non-loopback DirectUrl is strictly rejected.
        var badDoc = devDoc with { DirectUrl = new Uri("https://example.com/phish") };
        await Assert.ThrowsAsync<ArgumentException>(() => manager.ActivateAsync(host, badDoc));

        // 6. Disabling plugin reverts completely to vanilla zero-injection behavior.
        factory.LastInstance.EmitConsoleError(new HtmlPreviewConsoleError("error", "Stale", null, null, DateTimeOffset.UtcNow));
        Assert.Equal(1, manager.CapturedConsoleErrorCount);

        manager.ApplyStudioConfig(false, null);
        Assert.False(manager.CaptureConsoleErrors);
        Assert.False(manager.AllowCdnScripts);
        Assert.Equal(HtmlPreviewLeaseManager.DefaultIdleRecycleDelay, manager.IdleRecycleDelay);
        Assert.Equal(0, manager.CapturedConsoleErrorCount);
    }

    [Fact]
    public void WebPreviewDevServerViewModel_ValidatesLoopbackUrls()
    {
        var vm = new WebPreviewDevServerViewModel("http://localhost:5173");
        vm.EnsureInitialized();
        Assert.False(vm.HasValidationError);
        Assert.Equal("http://localhost:5173/", vm.ActiveUrl);
        Assert.Equal(1, vm.Revision);

        vm.UrlInput = "https://example.com";
        vm.Navigate();
        Assert.True(vm.HasValidationError);
        Assert.Null(vm.ActiveUrl);

        vm.UrlInput = "http://127.0.0.1:4173/preview";
        vm.Navigate();
        Assert.False(vm.HasValidationError);
        Assert.Equal("http://127.0.0.1:4173/preview", vm.ActiveUrl);
        Assert.Equal(2, vm.Revision);

        vm.Reload();
        Assert.Equal(3, vm.Revision);
    }

    private sealed class FakePreviewSlot : IHtmlPreviewSlot
    {
        public object? SlotContent { get; set; }
    }

    private sealed class ImmediateTestDispatcher : ZCode.Services.IUiDispatcher
    {
        public bool IsUiThread => true;
        public void Post(Action action) => action();
    }

    private sealed class FakePreviewBackendFactory : IHtmlPreviewBackendFactory
    {
        public FakePreviewBackendFactory(string engineId, HtmlPreviewEnginePreference preference, int priority)
        {
            EngineId = engineId;
            Preference = preference;
            Priority = priority;
        }

        public string EngineId { get; }
        public HtmlPreviewEnginePreference Preference { get; }
        public int Priority { get; }
        public int CreateCount { get; private set; }
        public FakePreviewBackend? LastInstance { get; private set; }
        public HtmlPreviewBackendContext? LastContext { get; private set; }

        public bool IsAvailable() => true;

        public IHtmlPreviewBackend Create(HtmlPreviewBackendContext context)
        {
            CreateCount++;
            LastContext = context;
            LastInstance = new FakePreviewBackend(EngineId);
            return LastInstance;
        }
    }

    private sealed class FakePreviewBackend : IHtmlPreviewBackend
    {
        private readonly Border _control = new();

        public FakePreviewBackend(string engineId) => EngineId = engineId;

        public string EngineId { get; }
        public string DisplayName => EngineId;
        public HtmlPreviewCapabilities Capabilities { get; } = new(true, true, true, false, true);
        public bool CaptureConsoleErrors { get; set; }
        public event Action<Uri?, bool>? NavigationCompleted;
        public event Action<HtmlPreviewConsoleError>? ConsoleErrorCaptured;
        public int LoadCount { get; private set; }
        public int UnloadCount { get; private set; }
        public bool Disposed { get; private set; }
        public Uri? LastLoadedUri { get; private set; }

        public void EmitConsoleError(HtmlPreviewConsoleError error) =>
            ConsoleErrorCaptured?.Invoke(error);

        public Control GetOrCreateHostControl() => _control;

        public Task LoadAsync(Uri? previewUri, HtmlPreviewDocument document, CancellationToken ct = default)
        {
            LoadCount++;
            LastLoadedUri = previewUri;
            NavigationCompleted?.Invoke(previewUri, true);
            return Task.CompletedTask;
        }

        public void SetTheme(bool isDark) => _ = isDark;

        public void Unload() => UnloadCount++;

        public void Dispose() => Disposed = true;
    }
}
