using System.Net.Http;
using System.Text;

namespace ZCode.Host.Host;

/// <summary>
/// Hard-capped HTTP helpers shared by the provider and OAuth clients. Reading a response body with
/// <see cref="HttpContent.ReadAsStringAsync()"/> buffers whatever the server sends, so a hostile or
/// misbehaving endpoint could exhaust host memory. <see cref="ReadBodyAsync"/> streams at most a
/// fixed number of bytes and treats anything larger as a protocol error.
/// </summary>
public static class BoundedHttp
{
    /// <summary>Default cap for small JSON control-plane responses.</summary>
    public const int DefaultMaxBytes = 256 * 1024;

    /// <summary>Thrown when a response body exceeds the caller's hard cap.</summary>
    public sealed class BodyTooLargeException(int maxBytes)
        : Exception($"HTTP response body exceeded {maxBytes} bytes")
    {
        public int MaxBytes { get; } = maxBytes;
    }

    /// <summary>
    /// Reads the whole body but never more than <paramref name="maxBytes"/>. A declared
    /// <c>Content-Length</c> over the cap fails before a single byte is buffered; an undeclared or
    /// chunked stream fails as soon as it crosses the cap.
    /// </summary>
    public static async Task<string> ReadBodyAsync(
        HttpResponseMessage resp,
        int maxBytes = DefaultMaxBytes,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resp);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        if (resp.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            throw new BodyTooLargeException(maxBytes);

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream(Math.Min(maxBytes, 64 * 1024));
        var chunk = new byte[16 * 1024];
        while (true)
        {
            int n = await stream.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
            if (n <= 0) break;
            if (buffer.Length + n > maxBytes)
                throw new BodyTooLargeException(maxBytes);
            buffer.Write(chunk, 0, n);
        }

        return GetEncoding(resp).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static Encoding GetEncoding(HttpResponseMessage resp)
    {
        var charset = resp.Content.Headers.ContentType?.CharSet;
        if (string.IsNullOrWhiteSpace(charset))
            return Encoding.UTF8;

        try
        {
            return Encoding.GetEncoding(charset.Trim('"', ' '));
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>
    /// Builds the default handler policy for outbound HTTP clients: never follow redirects (a
    /// redirect can smuggle credentials to another host) and recycle pooled connections so a long
    /// lived client picks up DNS changes.
    /// </summary>
    public static SocketsHttpHandler CreateDefaultHandler() => new()
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    };
}
