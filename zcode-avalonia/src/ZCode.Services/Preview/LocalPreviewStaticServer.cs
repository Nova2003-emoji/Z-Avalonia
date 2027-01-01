using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using ZCode.Domain.Preview;
using ZCode.Rpc;

namespace ZCode.Services.Preview;

/// <summary>
/// Zero-dependency, NativeAOT-safe loopback HTTP/1.1 static preview server backed directly by
/// <see cref="TcpListener"/> (no <c>HttpListener</c>, no Windows URLACL elevation).
/// <para>
/// Starts lazily on the first <see cref="Publish"/> call and stops completely on
/// <see cref="StopAsync"/> so idle apps hold zero sockets and zero preview buffers.
/// </para>
/// </summary>
public sealed class LocalPreviewStaticServer : IHtmlPreviewServer
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const long MaxFileBytes = 32L * 1024 * 1024;
    private const int MaxConcurrentConnections = 16;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(10);
    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    private const string RestrictedHtmlCsp =
        "default-src 'self' data: blob:; script-src 'none'; style-src 'self' 'unsafe-inline' data:; img-src 'self' data: blob:; font-src 'self' data:; object-src 'none'; base-uri 'self'";

    private const string InteractiveHtmlCsp =
        "default-src 'self' data: blob: 'unsafe-inline' 'unsafe-eval'; img-src 'self' data: blob: https: http:; style-src 'self' 'unsafe-inline' data: https:; font-src 'self' data: https:; object-src 'none'; base-uri 'self'";

    private const string InteractiveCdnHtmlCsp =
        "default-src 'self' data: blob: 'unsafe-inline' 'unsafe-eval'; script-src 'self' data: blob: 'unsafe-inline' 'unsafe-eval' https:; connect-src 'self' data: blob: https: ws: wss:; img-src 'self' data: blob: https: http:; style-src 'self' 'unsafe-inline' data: https:; font-src 'self' data: https:; object-src 'none'; base-uri 'self'";

    private readonly IRpcLogger _log;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _slots = new(MaxConcurrentConnections, MaxConcurrentConnections);

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _port;
    private string _token = string.Empty;
    private byte[] _tokenUtf8 = [];
    private PublishedTarget? _target;
    private int _allowCdnScripts;
    private int _disposed;

    public LocalPreviewStaticServer(IRpcLogger? logger = null)
    {
        _log = logger ?? NullRpcLogger.Instance;
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _listener is not null;
        }
    }

    public bool AllowCdnScripts
    {
        get => Volatile.Read(ref _allowCdnScripts) != 0;
        set => Volatile.Write(ref _allowCdnScripts, value ? 1 : 0);
    }

    public Uri Publish(HtmlPreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var normalizedRel = NormalizeRelativePath(document.RelativePath);
        if (normalizedRel.Length == 0)
        {
            normalizedRel = "index.html";
        }

        string? fullRoot = null;
        if (!string.IsNullOrWhiteSpace(document.WorkspaceRoot))
        {
            try
            {
                fullRoot = NormalizeRootPath(document.WorkspaceRoot);
            }
            catch
            {
                fullRoot = null;
            }
        }

        int port;
        string token;
        lock (_gate)
        {
            EnsureStartedLocked();
            _target = new PublishedTarget(
                fullRoot,
                normalizedRel,
                document.InMemoryHtml,
                document.PreferInMemory,
                document.AllowJavaScript);
            port = _port;
            token = _token;
        }

        var escapedSegments = string.Join('/',
            normalizedRel.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
        return new Uri($"http://127.0.0.1:{port}/{token}/{escapedSegments}?rev={document.Revision.ToString(CultureInfo.InvariantCulture)}");
    }

    public bool IsPreviewOrigin(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal)) return false;

        int port;
        byte[] tokenUtf8;
        lock (_gate)
        {
            if (_listener is null || _port <= 0 || _tokenUtf8.Length == 0) return false;
            port = _port;
            tokenUtf8 = _tokenUtf8;
        }

        if (uri.Port != port) return false;

        var rawPath = uri.AbsolutePath;
        if (rawPath.Length < 2 || rawPath[0] != '/') return false;
        var nextSlash = rawPath.IndexOf('/', 1);
        var candidateToken = nextSlash > 1 ? rawPath[1..nextSlash] : rawPath[1..];
        var candidateBytes = Encoding.UTF8.GetBytes(candidateToken);
        return candidateBytes.Length == tokenUtf8.Length
            && CryptographicOperations.FixedTimeEquals(candidateBytes, tokenUtf8);
    }

    public async Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptLoop;

        lock (_gate)
        {
            listener = _listener;
            cts = _cts;
            acceptLoop = _acceptLoop;
            _listener = null;
            _cts = null;
            _acceptLoop = null;
            _port = 0;
            _token = string.Empty;
            _tokenUtf8 = [];
            _target = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }

        if (listener is not null)
        {
            try { listener.Stop(); } catch { }
        }

        if (acceptLoop is not null)
        {
            try { await acceptLoop.ConfigureAwait(false); } catch { }
        }

        cts?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
        _slots.Dispose();
    }

    private void EnsureStartedLocked()
    {
        if (_listener is not null) return;

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;

        _token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _tokenUtf8 = Encoding.UTF8.GetBytes(_token);
        _port = endpoint.Port;
        _cts = new CancellationTokenSource();
        _listener = listener;

        var token = _cts.Token;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, token), CancellationToken.None);
        _log.Log(RpcLogLevel.Debug, $"[html-preview] loopback static server listening on 127.0.0.1:{_port}");
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            if (!_slots.Wait(0))
            {
                try { client.Dispose(); } catch { }
                continue;
            }

            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();
                using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                ioCts.CancelAfter(IoTimeout);

                var requestLine = await ReadRequestLineAsync(stream, ioCts.Token).ConfigureAwait(false);
                if (requestLine is null)
                {
                    return;
                }

                var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    await WriteStatusAsync(stream, 400, "Bad Request", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                var method = parts[0];
                var isHead = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
                if (!isHead && !string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteStatusAsync(stream, 405, "Method Not Allowed", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                var rawTarget = parts[1];
                var queryIdx = rawTarget.IndexOf('?');
                var rawPath = queryIdx >= 0 ? rawTarget[..queryIdx] : rawTarget;

                PublishedTarget? target;
                byte[] expectedToken;
                lock (_gate)
                {
                    target = _target;
                    expectedToken = _tokenUtf8;
                }

                if (target is null || expectedToken.Length == 0)
                {
                    await WriteStatusAsync(stream, 404, "Not Found", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                if (!TryExtractRelativePath(rawPath, expectedToken, out var requestedRel))
                {
                    await WriteStatusAsync(stream, 403, "Forbidden", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                var isEntryPath = string.Equals(requestedRel, target.EntryRelativePath, StringComparison.OrdinalIgnoreCase);

                // Prefer the live in-memory buffer for unsaved edits so changes preview immediately
                // without touching disk.
                var allowCdnScripts = AllowCdnScripts;
                if (isEntryPath && target.PreferInMemory && target.InMemoryHtml is not null)
                {
                    await WriteInMemoryHtmlAsync(stream, target.InMemoryHtml, target.AllowJavaScript, allowCdnScripts, isHead, ioCts.Token)
                        .ConfigureAwait(false);
                    return;
                }

                string? fullPath = null;
                if (!string.IsNullOrWhiteSpace(target.WorkspaceRoot))
                {
                    if (!TryResolveContainedFile(target.WorkspaceRoot, requestedRel, out var candidatePath))
                    {
                        await WriteStatusAsync(stream, 403, "Forbidden", ioCts.Token).ConfigureAwait(false);
                        return;
                    }
                    if (File.Exists(candidatePath))
                    {
                        fullPath = candidatePath;
                    }
                }

                if (fullPath is null)
                {
                    // Fallback to in-memory buffer for mock mode or remote/virtual workspaces where
                    // the entry file is not present on local disk.
                    if (isEntryPath && target.InMemoryHtml is not null)
                    {
                        await WriteInMemoryHtmlAsync(stream, target.InMemoryHtml, target.AllowJavaScript, allowCdnScripts, isHead, ioCts.Token)
                            .ConfigureAwait(false);
                        return;
                    }

                    await WriteStatusAsync(stream, 404, "Not Found", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                var info = new FileInfo(fullPath);
                if (info.Length > MaxFileBytes)
                {
                    await WriteStatusAsync(stream, 413, "Payload Too Large", ioCts.Token).ConfigureAwait(false);
                    return;
                }

                var contentType = ResolveContentType(fullPath);
                var isHtml = contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);
                var responseCsp = isHtml
                    ? ResolveHtmlCsp(target.AllowJavaScript, allowCdnScripts)
                    : null;

                var body = isHead
                    ? Array.Empty<byte>()
                    : await File.ReadAllBytesAsync(fullPath, ioCts.Token).ConfigureAwait(false);

                await WriteResponseAsync(
                    stream,
                    200,
                    "OK",
                    contentType,
                    body,
                    isHead,
                    responseCsp,
                    ioCts.Token,
                    contentLengthOverride: isHead ? info.Length : null).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal timeout or server shutdown.
        }
        catch (IOException)
        {
            // Client closed connection early.
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, $"[html-preview] request error: {ex.Message}");
        }
        finally
        {
            _slots.Release();
        }
    }

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        while (ms.Length < MaxHeaderBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, MaxHeaderBytes - ms.Length)), ct)
                .ConfigureAwait(false);
            if (read <= 0) return null;
            ms.Write(buffer, 0, read);

            var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            if (span.IndexOf(HeaderTerminator) >= 0)
            {
                var lineEnd = span.IndexOf("\r\n"u8);
                if (lineEnd <= 0) return null;
                return Encoding.ASCII.GetString(span[..lineEnd]);
            }
        }

        return null;
    }

    private static string ResolveHtmlCsp(bool allowJavaScript, bool allowCdnScripts)
    {
        if (!allowJavaScript) return RestrictedHtmlCsp;
        return allowCdnScripts ? InteractiveCdnHtmlCsp : InteractiveHtmlCsp;
    }

    private static Task WriteInMemoryHtmlAsync(
        NetworkStream stream,
        string html,
        bool allowJavaScript,
        bool allowCdnScripts,
        bool isHead,
        CancellationToken ct)
    {
        var htmlBytes = Encoding.UTF8.GetBytes(html);
        var csp = ResolveHtmlCsp(allowJavaScript, allowCdnScripts);
        return WriteResponseAsync(
            stream,
            200,
            "OK",
            "text/html; charset=utf-8",
            htmlBytes,
            isHead,
            csp,
            ct);
    }

    private static Task WriteStatusAsync(NetworkStream stream, int statusCode, string reason, CancellationToken ct) =>
        WriteResponseAsync(stream, statusCode, reason, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes(reason), isHead: false, csp: null, ct);

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] body,
        bool isHead,
        string? csp,
        CancellationToken ct,
        long? contentLengthOverride = null)
    {
        var length = contentLengthOverride ?? body.Length;
        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        if (!string.IsNullOrEmpty(csp))
        {
            sb.Append("Content-Security-Policy: ").Append(csp).Append("\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (!isHead && body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static bool TryExtractRelativePath(string rawPath, byte[] expectedTokenUtf8, out string relativePath)
    {
        relativePath = string.Empty;
        if (string.IsNullOrEmpty(rawPath) || rawPath[0] != '/') return false;

        var secondSlash = rawPath.IndexOf('/', 1);
        if (secondSlash <= 1) return false;

        var tokenPart = rawPath[1..secondSlash];
        var tokenBytes = Encoding.UTF8.GetBytes(tokenPart);
        if (tokenBytes.Length != expectedTokenUtf8.Length
            || !CryptographicOperations.FixedTimeEquals(tokenBytes, expectedTokenUtf8))
        {
            return false;
        }

        var tail = rawPath[(secondSlash + 1)..];
        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(tail);
        }
        catch
        {
            return false;
        }

        if (decoded.IndexOf('\0') >= 0 || decoded.IndexOf('\\') >= 0) return false;

        var normalized = NormalizeRelativePath(decoded);
        if (normalized.Length == 0) return false;

        foreach (var segment in normalized.Split('/'))
        {
            if (segment is "." or "..") return false;
        }

        relativePath = normalized;
        return true;
    }

    internal static bool TryResolveContainedFile(string normalizedRoot, string normalizedRelativePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(normalizedRoot) || string.IsNullOrWhiteSpace(normalizedRelativePath))
        {
            return false;
        }

        var osRelative = normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(normalizedRoot, osRelative));
        }
        catch
        {
            return false;
        }

        if (!IsInsideRoot(normalizedRoot, candidate))
        {
            return false;
        }

        // Guard against symlink / junction escapes outside the workspace root.
        try
        {
            if (File.Exists(candidate))
            {
                var fileInfo = new FileInfo(candidate);
                var resolved = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is not null)
                {
                    var resolvedPath = Path.GetFullPath(resolved.FullName);
                    if (!IsInsideRoot(normalizedRoot, resolvedPath))
                    {
                        return false;
                    }
                }
            }
        }
        catch
        {
            return false;
        }

        fullPath = candidate;
        return true;
    }

    private static string NormalizeRootPath(string root)
    {
        var full = Path.GetFullPath(root);
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsInsideRoot(string normalizedRoot, string candidateFullPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(candidateFullPath, normalizedRoot, comparison))
        {
            return false;
        }

        var prefix = normalizedRoot + Path.DirectorySeparatorChar;
        return candidateFullPath.StartsWith(prefix, comparison);
    }

    internal static string NormalizeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return string.Empty;
        var trimmed = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('/', parts);
    }

    internal static string ResolveContentType(string path)
    {
        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return "application/octet-stream";

        return ext.ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" or ".mjs" or ".cjs" => "text/javascript; charset=utf-8",
            ".json" or ".map" => "application/json; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".woff" => "font/woff",
            ".woff2" => "font/woff2",
            ".ttf" => "font/ttf",
            ".otf" => "font/otf",
            ".txt" or ".md" => "text/plain; charset=utf-8",
            ".xml" => "application/xml; charset=utf-8",
            ".wasm" => "application/wasm",
            _ => "application/octet-stream",
        };
    }

    private sealed record PublishedTarget(
        string? WorkspaceRoot,
        string EntryRelativePath,
        string? InMemoryHtml,
        bool PreferInMemory,
        bool AllowJavaScript);
}
