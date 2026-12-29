using System.Net;
using System.Text;
using Xunit;
using ZCode.Domain.Models;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;

namespace ZCode.Tests;

public sealed class BatchCHandFeelAndUpdatesTests : IDisposable
{
    private readonly string _tempDir;

    public BatchCHandFeelAndUpdatesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "zcode-batchc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void Shortcuts_include_ctrl_f_search_and_notify_live_palette_badges_on_remap()
    {
        var path = Path.Combine(_tempDir, "shortcuts.json");
        var vm = new ShortcutsViewModel(path);

        Assert.Equal("Ctrl+F", vm.GetGesture(ShortcutActionIds.SearchTranscript));
        Assert.True(vm.TryResolveAction("Ctrl+F", out var resolved));
        Assert.Equal(ShortcutActionIds.SearchTranscript, resolved);
        Assert.Equal("Ctrl+K", vm.CommandPaletteGesture);
        Assert.Contains("Ctrl+K", vm.CommandPaletteTooltip);

        var changeEvents = 0;
        vm.BindingsChanged += () => changeEvents++;

        Assert.True(vm.TrySetGesture(ShortcutActionIds.CommandPalette, "Ctrl+Shift+P"));
        Assert.Equal("Ctrl+Shift+P", vm.CommandPaletteGesture);
        Assert.Contains("Ctrl+Shift+P", vm.CommandPaletteTooltip);
        Assert.Equal(1, changeEvents);

        vm.ResetAll();
        Assert.Equal("Ctrl+K", vm.CommandPaletteGesture);
        Assert.Equal(2, changeEvents);
    }

    [Fact]
    public void Session_markdown_export_formats_messages_and_sanitizes_filename()
    {
        var messages = new[]
        {
            new TranscriptMessage("p1", TranscriptRole.User, "请帮我修复 bug", new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.Zero)),
            new TranscriptMessage("p2", TranscriptRole.Tool, "git diff --stat", new DateTimeOffset(2026, 12, 29, 10, 0, 5, TimeSpan.Zero), ToolName: "bash"),
            new TranscriptMessage("p3", TranscriptRole.Assistant, "已完成修复。\n```csharp\nreturn 0;\n```", new DateTimeOffset(2026, 12, 29, 10, 0, 10, TimeSpan.Zero)),
        };

        var md = SessionViewModel.BuildMarkdownExport(
            "修复测试",
            "glm-5",
            messages,
            new DateTimeOffset(2026, 12, 29, 10, 1, 0, TimeSpan.Zero));

        Assert.Contains("# 修复测试", md);
        Assert.Contains("`glm-5`", md);
        Assert.Contains("## 用户", md);
        Assert.Contains("## 工具：bash", md);
        Assert.Contains("## 助手", md);
        Assert.Contains("return 0;", md);

        var safeName = SessionViewModel.SuggestExportFileName("feat: fix / path * name?");
        Assert.EndsWith(".md", safeName);
        Assert.DoesNotContain("/", safeName);
        Assert.DoesNotContain("?", safeName);
    }

    [Theory]
    [InlineData("0.1.5", "0.1.6", -1)]
    [InlineData("v0.1.6", "0.1.6", 0)]
    [InlineData("0.2.0", "0.1.9", 1)]
    [InlineData("0.1.6-beta.1", "0.1.6", -1)]
    public void UpdateChecker_compares_semver_accurately(string current, string latest, int expectedSign)
    {
        var cmp = AppUpdateChecker.CompareVersions(current, latest);
        Assert.Equal(expectedSign, Math.Sign(cmp));
    }

    [Fact]
    public async Task UpdateChecker_detects_newer_release_and_blocks_untrusted_release_url()
    {
        var payload = """
        {
          "tag_name": "v0.2.0",
          "html_url": "https://evil.example/phish"
        }
        """;
        using var http = new HttpClient(new StubJsonHandler(HttpStatusCode.OK, payload));
        var result = await AppUpdateChecker.CheckLatestReleaseAsync(http, currentVersionOverride: "0.1.5");

        Assert.Equal(AppUpdateStatus.UpdateAvailable, result.Status);
        Assert.True(result.HasUpdate);
        Assert.Equal("0.2.0", result.LatestVersion);
        Assert.StartsWith(AppUpdateChecker.AllowedReleaseUrlPrefix, result.ReleaseUrl);
    }

    [Fact]
    public async Task UpdateChecker_reports_up_to_date_and_rejects_oversized_response()
    {
        using var upToDateHttp = new HttpClient(new StubJsonHandler(
            HttpStatusCode.OK,
            """{"tag_name":"v0.1.5","html_url":"https://github.com/Nova2003-emoji/Z-Avalonia/releases/tag/v0.1.5"}"""));
        var up = await AppUpdateChecker.CheckLatestReleaseAsync(upToDateHttp, currentVersionOverride: "0.1.5");
        Assert.Equal(AppUpdateStatus.UpToDate, up.Status);
        Assert.False(up.HasUpdate);

        var oversized = new string('x', AppUpdateChecker.MaxResponseBytes + 1024);
        using var bigHttp = new HttpClient(new StubJsonHandler(HttpStatusCode.OK, oversized));
        var failed = await AppUpdateChecker.CheckLatestReleaseAsync(bigHttp, currentVersionOverride: "0.1.5");
        Assert.Equal(AppUpdateStatus.Failed, failed.Status);
        Assert.False(failed.HasUpdate);
    }

    private sealed class StubJsonHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(resp);
        }
    }
}
