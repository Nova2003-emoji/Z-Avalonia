using ZCode.Services;
using ZCode.Services.DeepLinks;
using Xunit;

namespace ZCode.Tests;

public sealed class DeepLinkParserTests
{
    [Fact]
    public void Parses_a_windows_and_a_posix_workspace_link()
    {
        Assert.True(DeepLinkParser.TryParse("zcode://workspace/open?path=%2Fhome%2Fuser%2Fproj", out var posix, out _));
        Assert.NotNull(posix);
        Assert.Equal(DeepLinkKind.WorkspaceOpen, posix!.Kind);
        Assert.Equal("/home/user/proj", posix.Path);

        var windows = Uri.EscapeDataString(@"C:\work\项目");
        Assert.True(DeepLinkParser.TryParse($"zcode://workspace/open?path={windows}", out var win, out _));
        Assert.Equal(@"C:\work\项目", win!.Path);
    }

    [Theory]
    [InlineData("zcode://workspace/open?path=relative/dir")]
    [InlineData("zcode://workspace/open?path=%5C%5Cserver%5Cshare")]
    [InlineData("zcode://workspace/open?path=%2F%2Fserver%2Fshare")]
    [InlineData("zcode://workspace/open?path=%5C%5C%3F%5Cpipe%5Cx")]
    [InlineData("zcode://workspace/open?path=%2Fhome%2Fws%2F..%2Fetc")]
    [InlineData("zcode://workspace/open")]
    [InlineData("zcode://workspace/open?path=")]
    [InlineData("https://example.com/workspace/open?path=%2Fhome")]
    [InlineData("zcode://unknown/thing")]
    public void Rejects_unsafe_or_unknown_links(string raw)
    {
        Assert.False(DeepLinkParser.TryParse(raw, out var link, out var error));
        Assert.Null(link);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Rejects_relative_and_unc_paths_with_explicit_reasons()
    {
        Assert.False(DeepLinkParser.IsSafeWorkspacePath("relative/dir", out var relative));
        Assert.Contains("绝对", relative);

        Assert.False(DeepLinkParser.IsSafeWorkspacePath(@"\\server\share", out var unc));
        Assert.Contains("UNC", unc);

        Assert.False(DeepLinkParser.IsSafeWorkspacePath("//server/share", out var slash));
        Assert.Contains("UNC", slash);

        Assert.True(DeepLinkParser.IsSafeWorkspacePath("/home/user/proj", out _));
        Assert.True(DeepLinkParser.IsSafeWorkspacePath(@"C:\work\proj", out _));
    }

    [Fact]
    public void Parses_oauth_callbacks_and_requires_attribution_parameters()
    {
        Assert.True(DeepLinkParser.TryParse("zcode://oauth/callback?state=s1&code=c2", out var link, out _));
        Assert.Equal(DeepLinkKind.OAuthCallback, link!.Kind);
        Assert.Equal("s1", link.Parameters["state"]);
        Assert.Equal("c2", link.Parameters["code"]);

        Assert.False(DeepLinkParser.TryParse("zcode://oauth/callback", out _, out var error));
        Assert.Contains("state", error);
    }
}

public sealed class SingleInstanceTests
{
    [Fact]
    public async Task Second_instance_forwards_its_link_and_the_lock_is_released_on_dispose()
    {
        var directory = Path.Combine(Path.GetTempPath(), "zcode-instance-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.True(SingleInstance.TryAcquire(directory, null, out var primary));
            Assert.NotNull(primary);

            using (primary)
            {
                var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                primary!.SetHandler(line => received.TrySetResult(line));

                Assert.False(SingleInstance.TryAcquire(directory, "zcode://oauth/callback?state=s1", out var second));
                Assert.Null(second);

                var forwarded = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Contains("oauth/callback", forwarded);
            }

            Assert.True(SingleInstance.TryAcquire(directory, null, out var again));
            again!.Dispose();
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
