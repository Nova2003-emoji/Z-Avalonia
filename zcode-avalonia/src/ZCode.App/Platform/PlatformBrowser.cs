using System.Diagnostics;

namespace ZCode.App.Platform;

/// <summary>
/// Opens a URL with the platform browser through <see cref="ProcessStartInfo.UseShellExecute"/>.
/// No shell path is hard-coded: the OS resolves the default handler on Windows, macOS and Linux.
/// </summary>
public static class PlatformBrowser
{
    public static Task OpenAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return Task.CompletedTask;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            Console.Error.WriteLine("[browser] refused non-http(s) url");
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[browser] open failed: " + ex.Message);
            }
        });
    }
}
