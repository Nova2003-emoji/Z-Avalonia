using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Rpc;

namespace ZCode.Services.WebRemote;

/// <summary>Tunable security and resource limits for <see cref="LocalWebRemoteServer"/>.</summary>
public sealed record LocalWebRemoteServerOptions
{
    public int MaxHeaderBytes { get; init; } = 16 * 1024;
    public int MaxBodyBytes { get; init; } = 64 * 1024;
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public int MaxConcurrentConnections { get; init; } = 16;
    public int MaxConcurrentConnectionsPerIp { get; init; } = 8;
    public int MaxSseClients { get; init; } = 8;
    public int MaxSseClientsPerIp { get; init; } = 4;
    public TimeSpan SseKeepAliveInterval { get; init; } = TimeSpan.FromSeconds(15);
    public int RateLimitMaxFailures { get; init; } = 10;
    public TimeSpan RateLimitWindow { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan RateLimitLockout { get; init; } = TimeSpan.FromSeconds(60);
    public int MaxRateLimitEntries { get; init; } = 1024;
}

/// <summary>
/// Pure .NET 10 zero-dependency HTTP/1.1 + Server-Sent Events server backed directly by
/// <see cref="TcpListener"/> (no <c>HttpListener</c>, no URLACL / Admin elevation on Windows,
/// no third-party NuGet packages, NativeAOT-safe source-generated JSON).
/// </summary>
public sealed class LocalWebRemoteServer : IAsyncDisposable
{
    public const string SessionCookieName = "zcode_remote_session";

    private const string ApiCsp =
        "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    private readonly LocalWebRemoteServerOptions _options;
    private readonly IRpcLogger _log;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _stateGate = new();
    private readonly Lock _rateGate = new();
    private readonly Lock _slotGate = new();
    private readonly Lock _sessionGate = new();
    private readonly Dictionary<string, IpRateState> _rateStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _activeSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _connectionsByIp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _sseByIp = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, SseClient> _sseClients = new();
    private readonly SemaphoreSlim _connectionSlots;

    private const int MaxActiveSessions = 64;

    private ILocalWebRemoteBridge? _bridge;
    private TcpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private Task? _acceptLoopTask;
    private byte[] _tokenHash = [];
    private string _rawToken = string.Empty;
    private long _nextSseId;
    private int _disposed;

    public LocalWebRemoteServer(
        ILocalWebRemoteBridge? bridge = null,
        LocalWebRemoteServerOptions? options = null,
        IRpcLogger? logger = null,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? new LocalWebRemoteServerOptions();
        _log = logger ?? NullRpcLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _connectionSlots = new SemaphoreSlim(
            Math.Max(1, _options.MaxConcurrentConnections),
            Math.Max(1, _options.MaxConcurrentConnections));

        if (bridge is not null)
        {
            AttachBridge(bridge);
        }
    }

    public event Action? StateChanged;

    public bool IsRunning
    {
        get
        {
            lock (_stateGate) return _listener is not null;
        }
    }

    public IPAddress? BoundAddress
    {
        get
        {
            lock (_stateGate) return (_listener?.LocalEndpoint as IPEndPoint)?.Address;
        }
    }

    public int BoundPort
    {
        get
        {
            lock (_stateGate) return (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? 0;
        }
    }

    public int ConnectedSseClients => _sseClients.Count;

    public void AttachBridge(ILocalWebRemoteBridge? bridge)
    {
        ILocalWebRemoteBridge? previous;
        lock (_stateGate)
        {
            if (ReferenceEquals(_bridge, bridge)) return;
            previous = _bridge;
            _bridge = bridge;
        }

        if (previous is not null) previous.EventRaised -= BroadcastSseEvent;
        if (bridge is not null) bridge.EventRaised += BroadcastSseEvent;
    }

    /// <summary>
    /// Update the active access token immediately and drop all existing SSE streams so revoked
    /// credentials cannot keep receiving live deltas.
    /// </summary>
    public void UpdateAccessToken(string accessToken)
    {
        ValidateAccessTokenFormat(accessToken);
        var trimmed = accessToken.Trim();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        lock (_stateGate)
        {
            _rawToken = trimmed;
            _tokenHash = hash;
        }

        RevokeAllSessions();
        DisconnectAllSseClients();
        StateChanged?.Invoke();
    }

    /// <summary>Start listening on <paramref name="bindAddress"/>:<paramref name="port"/>.</summary>
    public async Task StartAsync(
        IPAddress bindAddress,
        int port,
        string accessToken,
        bool allowEphemeralPort = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(bindAddress);
        ValidateAccessTokenFormat(accessToken);

        if (!allowEphemeralPort && !WebRemoteSettingsStore.IsValidPort(port))
        {
            throw new ArgumentOutOfRangeException(nameof(port),
                $"端口必须在 {WebRemoteConfigState.MinPort}–{WebRemoteConfigState.MaxPort} 之间");
        }
        if (allowEphemeralPort && port is < 0 or > WebRemoteConfigState.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "端口范围无效");
        }

        await StopAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var trimmedToken = accessToken.Trim();
        var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmedToken));

        var listener = new TcpListener(bindAddress, port);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start(backlog: Math.Max(16, _options.MaxConcurrentConnections));

        var cts = new CancellationTokenSource();
        lock (_stateGate)
        {
            _rawToken = trimmedToken;
            _tokenHash = tokenHash;
            _listener = listener;
            _serverCts = cts;
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token), CancellationToken.None);
        }

        _log.Log(RpcLogLevel.Info, $"local web remote listening on {listener.LocalEndpoint}");
        StateChanged?.Invoke();
    }

    /// <summary>Gracefully stop listening, close all SSE streams, and release the TCP port.</summary>
    public async Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptTask;

        lock (_stateGate)
        {
            listener = _listener;
            cts = _serverCts;
            acceptTask = _acceptLoopTask;
            _listener = null;
            _serverCts = null;
            _acceptLoopTask = null;
        }

        if (cts is not null)
        {
            try { await cts.CancelAsync().ConfigureAwait(false); } catch { /* ignore */ }
        }

        RevokeAllSessions();
        DisconnectAllSseClients();

        if (listener is not null)
        {
            try { listener.Stop(); } catch { /* ignore */ }
            try { listener.Dispose(); } catch { /* ignore */ }
        }

        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Bounded shutdown wait.
            }
        }

        cts?.Dispose();

        if (listener is not null)
        {
            _log.Log(RpcLogLevel.Info, "local web remote stopped");
            StateChanged?.Invoke();
        }
    }

    public void BroadcastSseEvent(WebRemoteSseEventDto sseEvent)
    {
        if (sseEvent is null || _sseClients.IsEmpty) return;
        string json;
        try
        {
            json = ZCodeJson.Serialize(sseEvent);
        }
        catch
        {
            return;
        }

        var eventName = SanitizeSseToken(sseEvent.Type);
        var frame = $"event: {eventName}\ndata: {json}\n\n";
        foreach (var (_, client) in _sseClients)
        {
            client.Channel.Writer.TryWrite(frame);
        }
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

            var remoteIp = NormalizeRemoteIp(client.Client.RemoteEndPoint);
            if (!_connectionSlots.Wait(0))
            {
                _ = RejectBusyClientAsync(client);
                continue;
            }

            if (!TryAcquireIpConnectionSlot(remoteIp))
            {
                _connectionSlots.Release();
                _ = RejectBusyClientAsync(client);
                continue;
            }

            _ = Task.Run(() => HandleClientWrapperAsync(client, remoteIp, ct), CancellationToken.None);
        }
    }

    private bool TryAcquireIpConnectionSlot(string remoteIp)
    {
        var limit = Math.Max(1, _options.MaxConcurrentConnectionsPerIp);
        lock (_slotGate)
        {
            _connectionsByIp.TryGetValue(remoteIp, out var current);
            if (current >= limit) return false;
            _connectionsByIp[remoteIp] = current + 1;
            return true;
        }
    }

    private void ReleaseIpConnectionSlot(string remoteIp)
    {
        lock (_slotGate)
        {
            if (!_connectionsByIp.TryGetValue(remoteIp, out var current)) return;
            if (current <= 1) _connectionsByIp.Remove(remoteIp);
            else _connectionsByIp[remoteIp] = current - 1;
        }
    }

    private bool TryAcquireSseSlot(string remoteIp)
    {
        var globalLimit = Math.Max(1, _options.MaxSseClients);
        var perIpLimit = Math.Max(1, _options.MaxSseClientsPerIp);
        lock (_slotGate)
        {
            var totalSse = 0;
            foreach (var count in _sseByIp.Values) totalSse += count;
            if (totalSse >= globalLimit) return false;

            _sseByIp.TryGetValue(remoteIp, out var currentForIp);
            if (currentForIp >= perIpLimit) return false;

            _sseByIp[remoteIp] = currentForIp + 1;
            return true;
        }
    }

    private void ReleaseSseSlot(string remoteIp)
    {
        lock (_slotGate)
        {
            if (!_sseByIp.TryGetValue(remoteIp, out var current)) return;
            if (current <= 1) _sseByIp.Remove(remoteIp);
            else _sseByIp[remoteIp] = current - 1;
        }
    }

    private async Task RejectBusyClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();
                await WriteJsonResponseAsync(stream, 503, "Service Unavailable",
                    new WebRemoteErrorDto { Error = "服务器连接数已达上限，请稍后重试", Code = "too_many_connections" },
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Ignore write errors on rejected sockets.
        }
    }

    private async Task HandleClientWrapperAsync(TcpClient client, string remoteIp, CancellationToken serverCt)
    {
        var shortSlotReleased = 0;
        void ReleaseShortSlot()
        {
            if (Interlocked.Exchange(ref shortSlotReleased, 1) == 0)
            {
                ReleaseIpConnectionSlot(remoteIp);
                _connectionSlots.Release();
            }
        }

        try
        {
            using (client)
            {
                client.NoDelay = true;
                await HandleClientAsync(client, remoteIp, ReleaseShortSlot, serverCt).ConfigureAwait(false);
                try { client.Client.Shutdown(SocketShutdown.Send); } catch { /* ignore */ }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Expected on client disconnect or server shutdown.
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, "web remote connection error: " + ex.Message);
        }
        finally
        {
            ReleaseShortSlot();
        }
    }

    private async Task HandleClientAsync(
        TcpClient client,
        string remoteIp,
        Action releaseShortSlot,
        CancellationToken serverCt)
    {
        await using var stream = client.GetStream();

        var parsed = await ReadHttpRequestAsync(stream, serverCt).ConfigureAwait(false);
        if (parsed.ErrorStatus is { } errStatus)
        {
            await WriteJsonResponseAsync(stream, errStatus, ReasonPhrase(errStatus),
                new WebRemoteErrorDto { Error = parsed.ErrorMessage ?? "请求无效", Code = parsed.ErrorCode },
                serverCt).ConfigureAwait(false);
            return;
        }

        var req = parsed.Request!;
        var method = req.Method;
        var path = req.Path;

        if (!IsValidHostHeader(req, BoundAddress, BoundPort))
        {
            await WriteJsonResponseAsync(stream, 403, "Forbidden",
                new WebRemoteErrorDto { Error = "非法的 Host 请求头", Code = "invalid_host" },
                serverCt).ConfigureAwait(false);
            return;
        }

        if (string.Equals(method, "POST", StringComparison.Ordinal))
        {
            if (!IsSameOriginPostAllowed(req, BoundPort))
            {
                await WriteJsonResponseAsync(stream, 403, "Forbidden",
                    new WebRemoteErrorDto { Error = "拒绝跨源或跨端口请求", Code = "csrf_rejected" },
                    serverCt).ConfigureAwait(false);
                return;
            }
        }

        // 1) Public health endpoint (zero sensitive information).
        if (string.Equals(path, "/api/health", StringComparison.Ordinal))
        {
            if (!string.Equals(method, "GET", StringComparison.Ordinal))
            {
                await WriteMethodNotAllowedAsync(stream, "GET", serverCt).ConfigureAwait(false);
                return;
            }

            await WriteJsonResponseAsync(stream, 200, "OK", new WebRemoteHealthDto(), serverCt)
                .ConfigureAwait(false);
            return;
        }

        // 2) Root page + ?token=<token> pairing redirect that strips the token from URL history.
        if (string.Equals(path, "/", StringComparison.Ordinal))
        {
            if (!string.Equals(method, "GET", StringComparison.Ordinal))
            {
                await WriteMethodNotAllowedAsync(stream, "GET", serverCt).ConfigureAwait(false);
                return;
            }

            if (req.Query.TryGetValue("token", out var queryToken))
            {
                if (IsRateLimited(remoteIp, out var retryAfterSeconds))
                {
                    await WriteTooManyRequestsAsync(stream, retryAfterSeconds, serverCt).ConfigureAwait(false);
                    return;
                }

                if (VerifyToken(queryToken, out _))
                {
                    ClearRateLimit(remoteIp);
                    var authSessionToken = IssueSessionToken();
                    var cookieHeader = BuildSessionCookieHeader(authSessionToken);
                    await WriteRedirectAsync(stream, "/", cookieHeader, serverCt).ConfigureAwait(false);
                    return;
                }

                var lockedNow = RecordAuthFailure(remoteIp, out var lockoutSeconds);
                if (lockedNow)
                {
                    await WriteTooManyRequestsAsync(stream, lockoutSeconds, serverCt).ConfigureAwait(false);
                }
                else
                {
                    await WriteJsonResponseAsync(stream, 401, "Unauthorized",
                        new WebRemoteErrorDto { Error = "访问令牌无效", Code = "invalid_token" },
                        serverCt).ConfigureAwait(false);
                }
                return;
            }

            var nonce = GenerateCspNonce();
            var html = LocalWebRemoteHtml.Render(nonce);
            var htmlCsp =
                $"default-src 'none'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; " +
                "connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
            await WriteTextResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", html, htmlCsp,
                extraHeaders: null, serverCt).ConfigureAwait(false);
            return;
        }

        // 3) POST /api/auth/login
        if (string.Equals(path, "/api/auth/login", StringComparison.Ordinal))
        {
            if (!string.Equals(method, "POST", StringComparison.Ordinal))
            {
                await WriteMethodNotAllowedAsync(stream, "POST", serverCt).ConfigureAwait(false);
                return;
            }

            if (IsRateLimited(remoteIp, out var retryAfterSeconds))
            {
                await WriteTooManyRequestsAsync(stream, retryAfterSeconds, serverCt).ConfigureAwait(false);
                return;
            }

            WebRemoteAuthLoginRequest? login;
            try
            {
                login = ZCodeJson.Deserialize<WebRemoteAuthLoginRequest>(req.Body);
            }
            catch (JsonException)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request",
                    new WebRemoteErrorDto { Error = "请求体不是有效的 JSON", Code = "invalid_json" },
                    serverCt).ConfigureAwait(false);
                return;
            }

            if (login is not null && VerifyToken(login.Token, out _))
            {
                ClearRateLimit(remoteIp);
                var authSessionToken = IssueSessionToken();
                var cookieHeader = BuildSessionCookieHeader(authSessionToken);
                await WriteJsonResponseAsync(stream, 200, "OK",
                    new WebRemoteAuthStatusDto { Authenticated = true, Message = "验证成功" },
                    serverCt,
                    extraHeaders: [$"Set-Cookie: {cookieHeader}"])
                    .ConfigureAwait(false);
                return;
            }

            var lockedNow = RecordAuthFailure(remoteIp, out var lockoutSeconds);
            if (lockedNow)
            {
                await WriteTooManyRequestsAsync(stream, lockoutSeconds, serverCt).ConfigureAwait(false);
            }
            else
            {
                await WriteJsonResponseAsync(stream, 401, "Unauthorized",
                    new WebRemoteErrorDto { Error = "访问令牌无效", Code = "invalid_token" },
                    serverCt).ConfigureAwait(false);
            }
            return;
        }

        // 4) POST /api/auth/logout
        if (string.Equals(path, "/api/auth/logout", StringComparison.Ordinal))
        {
            if (!string.Equals(method, "POST", StringComparison.Ordinal))
            {
                await WriteMethodNotAllowedAsync(stream, "POST", serverCt).ConfigureAwait(false);
                return;
            }

            if (HasCookieAuth(req) && !HasBearerAuth(req) && !HasJsonContentType(req))
            {
                await WriteJsonResponseAsync(stream, 415, "Unsupported Media Type",
                    new WebRemoteErrorDto { Error = "Cookie 认证的 POST 请求必须使用 application/json Content-Type", Code = "unsupported_media_type" },
                    serverCt).ConfigureAwait(false);
                return;
            }

            RevokeSessionToken(ExtractSessionCookie(req));

            await WriteJsonResponseAsync(stream, 200, "OK",
                new WebRemoteAuthStatusDto { Authenticated = false, Message = "已退出" },
                serverCt,
                extraHeaders: [$"Set-Cookie: {SessionCookieName}=; HttpOnly; SameSite=Strict; Path=/; Max-Age=0"])
                .ConfigureAwait(false);
            return;
        }

        // 5) All remaining /api/* routes require valid Bearer token or HttpOnly session cookie.
        if (!path.StartsWith("/api/", StringComparison.Ordinal))
        {
            await WriteJsonResponseAsync(stream, 404, "Not Found",
                new WebRemoteErrorDto { Error = "未找到请求的资源", Code = "not_found" },
                serverCt).ConfigureAwait(false);
            return;
        }

        if (IsRateLimited(remoteIp, out var apiRetryAfter))
        {
            await WriteTooManyRequestsAsync(stream, apiRetryAfter, serverCt).ConfigureAwait(false);
            return;
        }

        var bearerToken = ExtractBearerToken(req);
        var cookieSession = bearerToken is null ? ExtractSessionCookie(req) : null;
        if (bearerToken is null && cookieSession is null)
        {
            await WriteJsonResponseAsync(stream, 401, "Unauthorized",
                new WebRemoteErrorDto { Error = "需要认证令牌", Code = "unauthorized" },
                serverCt,
                extraHeaders: ["WWW-Authenticate: Bearer realm=\"ZCode Local Web Remote\""])
                .ConfigureAwait(false);
            return;
        }

        var authenticated = bearerToken is not null
            ? VerifyToken(bearerToken, out _)
            : VerifySessionToken(cookieSession);
        if (!authenticated)
        {
            var lockedNow = RecordAuthFailure(remoteIp, out var lockoutSeconds);
            if (lockedNow)
            {
                await WriteTooManyRequestsAsync(stream, lockoutSeconds, serverCt).ConfigureAwait(false);
            }
            else
            {
                await WriteJsonResponseAsync(stream, 401, "Unauthorized",
                    new WebRemoteErrorDto { Error = "访问令牌无效或已过期", Code = "invalid_token" },
                    serverCt,
                    extraHeaders: ["WWW-Authenticate: Bearer realm=\"ZCode Local Web Remote\""])
                    .ConfigureAwait(false);
            }
            return;
        }

        ClearRateLimit(remoteIp);

        if (string.Equals(method, "POST", StringComparison.Ordinal) &&
            !HasBearerAuth(req) &&
            !HasJsonContentType(req))
        {
            await WriteJsonResponseAsync(stream, 415, "Unsupported Media Type",
                new WebRemoteErrorDto { Error = "Cookie 认证的 POST 请求必须使用 application/json Content-Type", Code = "unsupported_media_type" },
                serverCt).ConfigureAwait(false);
            return;
        }

        // 6) SSE endpoint: GET /api/events
        if (string.Equals(path, "/api/events", StringComparison.Ordinal))
        {
            if (!string.Equals(method, "GET", StringComparison.Ordinal))
            {
                await WriteMethodNotAllowedAsync(stream, "GET", serverCt).ConfigureAwait(false);
                return;
            }

            await HandleSseAsync(stream, remoteIp, releaseShortSlot, serverCt).ConfigureAwait(false);
            return;
        }

        var bridge = GetBridge();
        if (bridge is null)
        {
            await WriteJsonResponseAsync(stream, 503, "Service Unavailable",
                new WebRemoteErrorDto { Error = "桌面会话桥接尚未就绪", Code = "bridge_unavailable" },
                serverCt).ConfigureAwait(false);
            return;
        }

        // 7) GET /api/state
        if (string.Equals(path, "/api/state", StringComparison.Ordinal))
        {
            if (!string.Equals(method, "GET", StringComparison.Ordinal))
            {
                await WriteMethodNotAllowedAsync(stream, "GET", serverCt).ConfigureAwait(false);
                return;
            }

            var state = await bridge.GetStateAsync(serverCt).ConfigureAwait(false);
            await WriteJsonResponseAsync(stream, 200, "OK", state, serverCt).ConfigureAwait(false);
            return;
        }

        // 8) /api/sessions/{sessionId}/{action}
        if (TryMatchThreeSegmentApi(path, "sessions", out var sessionId, out var sessionAction))
        {
            if (string.Equals(sessionAction, "messages", StringComparison.Ordinal))
            {
                if (!string.Equals(method, "GET", StringComparison.Ordinal))
                {
                    await WriteMethodNotAllowedAsync(stream, "GET", serverCt).ConfigureAwait(false);
                    return;
                }

                var limit = 100;
                if (req.Query.TryGetValue("limit", out var limitRaw) &&
                    int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLimit))
                {
                    limit = Math.Clamp(parsedLimit, 1, 500);
                }

                var messages = await bridge.GetSessionMessagesAsync(sessionId, limit, serverCt).ConfigureAwait(false);
                if (messages is null)
                {
                    await WriteJsonResponseAsync(stream, 404, "Not Found",
                        new WebRemoteErrorDto { Error = "会话不存在", Code = "session_not_found" },
                        serverCt).ConfigureAwait(false);
                    return;
                }

                await WriteJsonResponseAsync(stream, 200, "OK", messages, serverCt).ConfigureAwait(false);
                return;
            }

            if (string.Equals(sessionAction, "send", StringComparison.Ordinal))
            {
                if (!string.Equals(method, "POST", StringComparison.Ordinal))
                {
                    await WriteMethodNotAllowedAsync(stream, "POST", serverCt).ConfigureAwait(false);
                    return;
                }

                WebRemoteSendRequestDto? sendReq;
                try
                {
                    sendReq = ZCodeJson.Deserialize<WebRemoteSendRequestDto>(req.Body);
                }
                catch (JsonException)
                {
                    await WriteJsonResponseAsync(stream, 400, "Bad Request",
                        new WebRemoteErrorDto { Error = "请求体不是有效的 JSON", Code = "invalid_json" },
                        serverCt).ConfigureAwait(false);
                    return;
                }

                if (sendReq is null || string.IsNullOrWhiteSpace(sendReq.Text))
                {
                    await WriteJsonResponseAsync(stream, 400, "Bad Request",
                        new WebRemoteErrorDto { Error = "消息内容不能为空", Code = "empty_text" },
                        serverCt).ConfigureAwait(false);
                    return;
                }

                try
                {
                    var result = await bridge.SendMessageAsync(sessionId, sendReq.Text, serverCt).ConfigureAwait(false);
                    await WriteJsonResponseAsync(stream, 200, "OK", result, serverCt).ConfigureAwait(false);
                }
                catch (KeyNotFoundException ex)
                {
                    await WriteJsonResponseAsync(stream, 404, "Not Found",
                        new WebRemoteErrorDto { Error = ex.Message, Code = "session_not_found" },
                        serverCt).ConfigureAwait(false);
                }
                catch (ArgumentException ex)
                {
                    await WriteJsonResponseAsync(stream, 400, "Bad Request",
                        new WebRemoteErrorDto { Error = ex.Message, Code = "invalid_request" },
                        serverCt).ConfigureAwait(false);
                }
                return;
            }

            if (string.Equals(sessionAction, "interrupt", StringComparison.Ordinal))
            {
                if (!string.Equals(method, "POST", StringComparison.Ordinal))
                {
                    await WriteMethodNotAllowedAsync(stream, "POST", serverCt).ConfigureAwait(false);
                    return;
                }

                try
                {
                    var result = await bridge.InterruptSessionAsync(sessionId, serverCt).ConfigureAwait(false);
                    await WriteJsonResponseAsync(stream, 200, "OK", result, serverCt).ConfigureAwait(false);
                }
                catch (KeyNotFoundException ex)
                {
                    await WriteJsonResponseAsync(stream, 404, "Not Found",
                        new WebRemoteErrorDto { Error = ex.Message, Code = "session_not_found" },
                        serverCt).ConfigureAwait(false);
                }
                return;
            }
        }

        // 9) POST /api/permissions/{requestId}/respond
        if (TryMatchThreeSegmentApi(path, "permissions", out var requestId, out var permAction) &&
            string.Equals(permAction, "respond", StringComparison.Ordinal))
        {
            if (!string.Equals(method, "POST", StringComparison.Ordinal))
            {
                await WriteMethodNotAllowedAsync(stream, "POST", serverCt).ConfigureAwait(false);
                return;
            }

            WebRemotePermissionRespondRequestDto? respondReq;
            try
            {
                respondReq = ZCodeJson.Deserialize<WebRemotePermissionRespondRequestDto>(req.Body);
            }
            catch (JsonException)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request",
                    new WebRemoteErrorDto { Error = "请求体不是有效的 JSON", Code = "invalid_json" },
                    serverCt).ConfigureAwait(false);
                return;
            }

            if (respondReq is null || string.IsNullOrWhiteSpace(respondReq.Decision))
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request",
                    new WebRemoteErrorDto { Error = "缺少审批决定 (decision)", Code = "missing_decision" },
                    serverCt).ConfigureAwait(false);
                return;
            }

            try
            {
                var result = await bridge.RespondPermissionAsync(requestId, respondReq.Decision.Trim(), serverCt)
                    .ConfigureAwait(false);
                await WriteJsonResponseAsync(stream, 200, "OK", result, serverCt).ConfigureAwait(false);
            }
            catch (KeyNotFoundException ex)
            {
                await WriteJsonResponseAsync(stream, 404, "Not Found",
                    new WebRemoteErrorDto { Error = ex.Message, Code = "permission_not_found" },
                    serverCt).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request",
                    new WebRemoteErrorDto { Error = ex.Message, Code = "invalid_decision" },
                    serverCt).ConfigureAwait(false);
            }
            return;
        }

        await WriteJsonResponseAsync(stream, 404, "Not Found",
            new WebRemoteErrorDto { Error = "未知 API 路径", Code = "not_found" },
            serverCt).ConfigureAwait(false);
    }

    private async Task HandleSseAsync(
        NetworkStream stream,
        string remoteIp,
        Action releaseShortSlot,
        CancellationToken serverCt)
    {
        if (!TryAcquireSseSlot(remoteIp))
        {
            await WriteJsonResponseAsync(stream, 503, "Service Unavailable",
                new WebRemoteErrorDto { Error = "实时事件订阅客户端数已达上限", Code = "too_many_sse_clients" },
                serverCt).ConfigureAwait(false);
            return;
        }

        // Promote from short-lived HTTP slot to dedicated SSE slot so SSE streams never starve
        // regular API requests.
        releaseShortSlot();

        var id = Interlocked.Increment(ref _nextSseId);
        using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        var sseClient = new SseClient(channel, clientCts);
        if (!_sseClients.TryAdd(id, sseClient))
        {
            ReleaseSseSlot(remoteIp);
            return;
        }

        StateChanged?.Invoke();

        try
        {
            var headerText =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: text/event-stream; charset=utf-8\r\n" +
                "Connection: keep-alive\r\n" +
                "X-Accel-Buffering: no\r\n" +
                BuildSecurityHeaders(ApiCsp) +
                "\r\n" +
                ": connected\n\n";
            var headerBytes = Encoding.UTF8.GetBytes(headerText);
            await WriteAndFlushWithTimeoutAsync(stream, headerBytes, clientCts.Token).ConfigureAwait(false);

            var keepAliveInterval = _options.SseKeepAliveInterval > TimeSpan.Zero
                ? _options.SseKeepAliveInterval
                : TimeSpan.FromSeconds(15);
            var pingBytes = ": ping\n\n"u8.ToArray();

            Task<bool>? readWait = null;
            while (!clientCts.Token.IsCancellationRequested)
            {
                if (readWait is null)
                {
                    try
                    {
                        readWait = channel.Reader.WaitToReadAsync(clientCts.Token).AsTask();
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(clientCts.Token);
                var delayTask = Task.Delay(keepAliveInterval, delayCts.Token);
                var completed = await Task.WhenAny(readWait, delayTask).ConfigureAwait(false);

                if (ReferenceEquals(completed, readWait))
                {
                    delayCts.Cancel();
                    var ready = await readWait.ConfigureAwait(false);
                    readWait = null;
                    if (!ready) break;
                    while (channel.Reader.TryRead(out var payload))
                    {
                        var data = Encoding.UTF8.GetBytes(payload);
                        await WriteBytesWithTimeoutAsync(stream, data, clientCts.Token).ConfigureAwait(false);
                    }
                    await FlushWithTimeoutAsync(stream, clientCts.Token).ConfigureAwait(false);
                }
                else
                {
                    if (clientCts.Token.IsCancellationRequested) break;
                    await WriteAndFlushWithTimeoutAsync(stream, pingBytes, clientCts.Token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _sseClients.TryRemove(id, out _);
            ReleaseSseSlot(remoteIp);
            channel.Writer.TryComplete();
            StateChanged?.Invoke();
        }
    }

    private void DisconnectAllSseClients()
    {
        foreach (var (id, client) in _sseClients)
        {
            if (_sseClients.TryRemove(id, out _))
            {
                client.Channel.Writer.TryComplete();
                try { client.Cts.Cancel(); } catch { /* ignore */ }
            }
        }
    }

    private ILocalWebRemoteBridge? GetBridge()
    {
        lock (_stateGate) return _bridge;
    }

    private bool VerifyToken(string? candidate, out string canonicalToken)
    {
        canonicalToken = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate)) return false;

        byte[] expectedHash;
        string raw;
        lock (_stateGate)
        {
            expectedHash = _tokenHash;
            raw = _rawToken;
        }

        if (expectedHash.Length != 32) return false;

        var trimmed = candidate.Trim();
        Span<byte> candidateHash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(trimmed), candidateHash);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, candidateHash))
        {
            return false;
        }

        canonicalToken = raw;
        return true;
    }

    private string IssueSessionToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        var sessionToken = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hashKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionToken)));
        var now = _timeProvider.GetUtcNow();

        lock (_sessionGate)
        {
            if (_activeSessions.Count >= MaxActiveSessions)
            {
                string? oldestKey = null;
                var oldestTs = DateTimeOffset.MaxValue;
                foreach (var (k, ts) in _activeSessions)
                {
                    if (ts < oldestTs)
                    {
                        oldestTs = ts;
                        oldestKey = k;
                    }
                }
                if (oldestKey is not null) _activeSessions.Remove(oldestKey);
            }
            _activeSessions[hashKey] = now;
        }

        return sessionToken;
    }

    private bool VerifySessionToken(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var hashKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidate.Trim())));
        lock (_sessionGate)
        {
            if (!_activeSessions.ContainsKey(hashKey)) return false;
            _activeSessions[hashKey] = _timeProvider.GetUtcNow();
            return true;
        }
    }

    private void RevokeSessionToken(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return;
        var hashKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidate.Trim())));
        lock (_sessionGate)
        {
            _activeSessions.Remove(hashKey);
        }
    }

    private void RevokeAllSessions()
    {
        lock (_sessionGate)
        {
            _activeSessions.Clear();
        }
    }

    private bool IsRateLimited(string remoteIp, out int retryAfterSeconds)
    {
        retryAfterSeconds = 0;
        var now = _timeProvider.GetUtcNow();
        lock (_rateGate)
        {
            if (_rateStates.TryGetValue(remoteIp, out var state) && state.LockedUntil is { } lockedUntil)
            {
                if (lockedUntil > now)
                {
                    retryAfterSeconds = Math.Max(1, (int)Math.Ceiling((lockedUntil - now).TotalSeconds));
                    return true;
                }

                state.LockedUntil = null;
                state.Failures.Clear();
            }
            return false;
        }
    }

    private bool RecordAuthFailure(string remoteIp, out int lockoutSeconds)
    {
        lockoutSeconds = 0;
        var now = _timeProvider.GetUtcNow();
        var cutoff = now - _options.RateLimitWindow;

        lock (_rateGate)
        {
            var maxEntries = Math.Max(64, _options.MaxRateLimitEntries);
            if (_rateStates.Count > 256 && !_rateStates.ContainsKey(remoteIp))
            {
                PruneRateStatesLocked(now);
            }

            if (!_rateStates.ContainsKey(remoteIp) && _rateStates.Count >= maxEntries)
            {
                EvictOldestRateStateLocked();
            }

            if (!_rateStates.TryGetValue(remoteIp, out var state))
            {
                state = new IpRateState();
                _rateStates[remoteIp] = state;
            }

            state.LastActivity = now;

            while (state.Failures.Count > 0 && state.Failures.Peek() < cutoff)
            {
                state.Failures.Dequeue();
            }

            state.Failures.Enqueue(now);
            if (state.Failures.Count >= _options.RateLimitMaxFailures)
            {
                state.LockedUntil = now + _options.RateLimitLockout;
                state.Failures.Clear();
                lockoutSeconds = Math.Max(1, (int)Math.Ceiling(_options.RateLimitLockout.TotalSeconds));
                return true;
            }

            return false;
        }
    }

    private void EvictOldestRateStateLocked()
    {
        string? oldestIp = null;
        var oldestTs = DateTimeOffset.MaxValue;
        foreach (var (ip, state) in _rateStates)
        {
            if (state.LastActivity < oldestTs)
            {
                oldestTs = state.LastActivity;
                oldestIp = ip;
            }
        }
        if (oldestIp is not null)
        {
            _rateStates.Remove(oldestIp);
        }
    }

    private void ClearRateLimit(string remoteIp)
    {
        lock (_rateGate)
        {
            _rateStates.Remove(remoteIp);
        }
    }

    private void PruneRateStatesLocked(DateTimeOffset now)
    {
        var cutoff = now - _options.RateLimitWindow;
        var stale = new List<string>();
        foreach (var (ip, state) in _rateStates)
        {
            var isLocked = state.LockedUntil is { } until && until > now;
            while (state.Failures.Count > 0 && state.Failures.Peek() < cutoff)
            {
                state.Failures.Dequeue();
            }
            if (!isLocked && state.Failures.Count == 0) stale.Add(ip);
        }
        foreach (var ip in stale) _rateStates.Remove(ip);
    }

    private async Task<HttpReadResult> ReadHttpRequestAsync(NetworkStream stream, CancellationToken serverCt)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        readCts.CancelAfter(_options.ReadTimeout);
        var ct = readCts.Token;

        var maxHeader = Math.Max(1024, _options.MaxHeaderBytes);
        var buffer = new byte[Math.Min(maxHeader + 4, 8192)];
        var headerBytes = new MemoryStream(capacity: 1024);
        int headerEndIndex = -1;

        while (headerEndIndex < 0)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!serverCt.IsCancellationRequested)
            {
                return HttpReadResult.Error(408, "请求超时", "request_timeout");
            }

            if (read == 0)
            {
                return HttpReadResult.Error(400, "连接提前关闭", "empty_request");
            }

            headerBytes.Write(buffer, 0, read);
            var span = headerBytes.GetBuffer().AsSpan(0, (int)headerBytes.Length);
            headerEndIndex = span.IndexOf(HeaderTerminator);

            if (headerEndIndex < 0 && headerBytes.Length > maxHeader)
            {
                return HttpReadResult.Error(431, "请求头过大", "headers_too_large");
            }
        }

        if (headerEndIndex > maxHeader)
        {
            return HttpReadResult.Error(431, "请求头过大", "headers_too_large");
        }

        var fullBuffer = headerBytes.GetBuffer();
        var totalBuffered = (int)headerBytes.Length;
        var headerText = Encoding.ASCII.GetString(fullBuffer, 0, headerEndIndex);
        var lines = headerText.Split("\r\n");
        if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
        {
            return HttpReadResult.Error(400, "缺少 HTTP 请求行", "malformed_request");
        }

        var requestParts = lines[0].Split(' ');
        if (requestParts.Length != 3)
        {
            return HttpReadResult.Error(400, "HTTP 请求行格式无效", "malformed_request_line");
        }

        var method = requestParts[0];
        var rawTarget = requestParts[1];
        var version = requestParts[2];

        if (!IsValidHttpMethod(method) ||
            !rawTarget.StartsWith('/') ||
            rawTarget.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
            version is not ("HTTP/1.1" or "HTTP/1.0"))
        {
            return HttpReadResult.Error(400, "HTTP 请求行格式无效", "malformed_request_line");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        long? contentLength = null;

        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return HttpReadResult.Error(400, "HTTP 请求头格式无效", "malformed_header");
            }

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Length == 0)
            {
                return HttpReadResult.Error(400, "HTTP 请求头名称为空", "malformed_header");
            }

            if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                return HttpReadResult.Error(400, "不支持 Transfer-Encoding", "unsupported_transfer_encoding");
            }

            if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLen) ||
                    parsedLen < 0)
                {
                    return HttpReadResult.Error(400, "Content-Length 无效", "invalid_content_length");
                }
                if (contentLength is { } prev && prev != parsedLen)
                {
                    return HttpReadResult.Error(400, "重复且冲突的 Content-Length", "conflicting_content_length");
                }
                contentLength = parsedLen;
            }

            if (headers.TryGetValue(name, out var existing))
            {
                headers[name] = string.Equals(name, "Cookie", StringComparison.OrdinalIgnoreCase)
                    ? existing + "; " + value
                    : existing + ", " + value;
            }
            else
            {
                headers[name] = value;
            }
        }

        if (version == "HTTP/1.1" && !headers.ContainsKey("Host"))
        {
            return HttpReadResult.Error(400, "HTTP/1.1 缺少 Host 请求头", "missing_host");
        }

        var bodyLength = contentLength ?? 0;
        if (bodyLength > _options.MaxBodyBytes)
        {
            return HttpReadResult.Error(413, $"请求体超过上限（{_options.MaxBodyBytes} 字节）", "payload_too_large");
        }

        byte[] body;
        if (bodyLength == 0)
        {
            body = [];
        }
        else
        {
            body = new byte[bodyLength];
            var bodyStartOffset = headerEndIndex + HeaderTerminator.Length;
            var alreadyRead = Math.Min((int)bodyLength, Math.Max(0, totalBuffered - bodyStartOffset));
            if (alreadyRead > 0)
            {
                Buffer.BlockCopy(fullBuffer, bodyStartOffset, body, 0, alreadyRead);
            }

            var remaining = (int)bodyLength - alreadyRead;
            var offset = alreadyRead;
            while (remaining > 0)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(body.AsMemory(offset, remaining), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!serverCt.IsCancellationRequested)
                {
                    return HttpReadResult.Error(408, "读取请求体超时", "request_timeout");
                }

                if (read == 0)
                {
                    return HttpReadResult.Error(400, "请求体不完整", "incomplete_body");
                }

                offset += read;
                remaining -= read;
            }
        }

        if (!TryParseTarget(rawTarget, out var path, out var query))
        {
            return HttpReadResult.Error(400, "查询参数编码无效", "invalid_query");
        }

        return HttpReadResult.Ok(new HttpRequest(method, path, query, headers, body));
    }

    private static bool TryParseTarget(
        string rawTarget,
        out string path,
        out Dictionary<string, string> query)
    {
        query = new Dictionary<string, string>(StringComparer.Ordinal);
        var qIndex = rawTarget.IndexOf('?');
        if (qIndex < 0)
        {
            path = rawTarget;
            return true;
        }

        path = rawTarget[..qIndex];
        var queryStr = rawTarget[(qIndex + 1)..];
        try
        {
            foreach (var part in queryStr.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq < 0)
                {
                    if (HasInvalidPercentEncoding(part)) return false;
                    query[Uri.UnescapeDataString(part)] = string.Empty;
                }
                else
                {
                    var rawK = part[..eq];
                    var rawV = part[(eq + 1)..];
                    if (HasInvalidPercentEncoding(rawK) || HasInvalidPercentEncoding(rawV)) return false;
                    var k = Uri.UnescapeDataString(rawK);
                    var v = Uri.UnescapeDataString(rawV.Replace('+', ' '));
                    query[k] = v;
                }
            }
            return true;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    private static bool HasInvalidPercentEncoding(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '%') continue;
            if (i + 2 >= value.Length || !Uri.IsHexDigit(value[i + 1]) || !Uri.IsHexDigit(value[i + 2]))
            {
                return true;
            }
            i += 2;
        }
        return false;
    }

    private static bool HasCookieAuth(HttpRequest req) =>
        req.Headers.TryGetValue("Cookie", out var cookieHeader) &&
        cookieHeader.Contains(SessionCookieName + "=", StringComparison.Ordinal);

    private static bool HasBearerAuth(HttpRequest req) =>
        req.Headers.TryGetValue("Authorization", out var authHeader) &&
        authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) &&
        authHeader["Bearer ".Length..].Trim().Length > 0;

    private static bool HasJsonContentType(HttpRequest req)
    {
        if (!req.Headers.TryGetValue("Content-Type", out var contentType) ||
            string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }
        var mediaType = contentType.Split(';', 2)[0].Trim();
        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TrySplitHostAndPort(string rawHost, out string host, out int? port)
    {
        host = string.Empty;
        port = null;
        var trimmed = rawHost.Trim();
        if (trimmed.Length == 0 || trimmed.IndexOfAny(['/', '\\', '@', ' ', '\t']) >= 0)
        {
            return false;
        }

        if (trimmed.StartsWith('['))
        {
            var close = trimmed.IndexOf(']');
            if (close <= 1) return false;
            host = trimmed[1..close];
            if (close + 1 < trimmed.Length)
            {
                if (trimmed[close + 1] != ':') return false;
                if (!int.TryParse(trimmed[(close + 2)..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
                    parsed is < 1 or > 65535)
                {
                    return false;
                }
                port = parsed;
            }
            return true;
        }

        var colon = trimmed.LastIndexOf(':');
        if (colon > 0 && trimmed.IndexOf(':') == colon)
        {
            host = trimmed[..colon];
            if (!int.TryParse(trimmed[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
                parsed is < 1 or > 65535)
            {
                return false;
            }
            port = parsed;
            return host.Length > 0;
        }

        host = trimmed;
        return true;
    }

    private static bool IsValidHostHeader(HttpRequest req, IPAddress? boundAddress, int boundPort)
    {
        if (!req.Headers.TryGetValue("Host", out var rawHost) || string.IsNullOrWhiteSpace(rawHost))
        {
            // HTTP/1.1 without Host is already rejected with 400; disallow Host-less POST on HTTP/1.0 too.
            return !string.Equals(req.Method, "POST", StringComparison.Ordinal);
        }

        if (!TrySplitHostAndPort(rawHost, out var host, out var port))
        {
            return false;
        }

        if (port is { } p && boundPort > 0 && p != boundPort)
        {
            return false;
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(host, out var parsedIp))
        {
            var normalized = parsedIp.IsIPv4MappedToIPv6 ? parsedIp.MapToIPv4() : parsedIp;
            if (IPAddress.IsLoopback(normalized)) return true;
            if (boundAddress is not null && normalized.Equals(boundAddress)) return true;
            if (normalized.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = normalized.GetAddressBytes();
                var isRfc1918 = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
                var isTailscale = b[0] == 100 && b[1] is >= 64 and <= 127;
                var isLinkLocal = b[0] == 169 && b[1] == 254;
                return isRfc1918 || isTailscale || isLinkLocal;
            }
            return normalized.IsIPv6LinkLocal || normalized.IsIPv6SiteLocal || normalized.IsIPv6UniqueLocal;
        }

        // Allow Tailscale MagicDNS (*.ts.net) and local machine hostname / mDNS (.local).
        if (host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase) && host.Length > ".ts.net".Length)
        {
            return true;
        }

        var machine = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machine) &&
            (string.Equals(host, machine, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(host, machine + ".local", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static bool IsSameOriginPostAllowed(HttpRequest req, int boundPort)
    {
        if (req.Headers.TryGetValue("Sec-Fetch-Site", out var fetchSite) &&
            !string.IsNullOrWhiteSpace(fetchSite))
        {
            var normalizedSite = fetchSite.Trim();
            if (!string.Equals(normalizedSite, "same-origin", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(normalizedSite, "none", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (req.Headers.TryGetValue("Origin", out var rawOrigin) &&
            !string.IsNullOrWhiteSpace(rawOrigin))
        {
            if (string.Equals(rawOrigin.Trim(), "null", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!Uri.TryCreate(rawOrigin.Trim(), UriKind.Absolute, out var originUri) ||
                (!string.Equals(originUri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(originUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (!req.Headers.TryGetValue("Host", out var rawHost) ||
                !TrySplitHostAndPort(rawHost, out var hostName, out var hostPort))
            {
                return false;
            }

            var originHost = originUri.Host.Trim('[', ']');
            if (!string.Equals(originHost, hostName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var expectedPort = hostPort ?? (boundPort > 0 ? boundPort : originUri.Port);
            if (originUri.Port != expectedPort)
            {
                return false;
            }
        }

        return true;
    }

    private static string? ExtractBearerToken(HttpRequest req)
    {
        if (req.Headers.TryGetValue("Authorization", out var authHeader) &&
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader["Bearer ".Length..].Trim();
            if (token.Length > 0) return token;
        }
        return null;
    }

    private static string? ExtractSessionCookie(HttpRequest req)
    {
        if (req.Headers.TryGetValue("Cookie", out var cookieHeader))
        {
            foreach (var segment in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = segment.Trim();
                var eq = trimmed.IndexOf('=');
                if (eq <= 0) continue;
                var name = trimmed[..eq].Trim();
                if (string.Equals(name, SessionCookieName, StringComparison.Ordinal))
                {
                    var val = trimmed[(eq + 1)..].Trim();
                    if (val.Length > 0) return val;
                }
            }
        }
        return null;
    }

    private static bool TryMatchThreeSegmentApi(
        string path,
        string resource,
        out string id,
        out string action)
    {
        id = string.Empty;
        action = string.Empty;
        var prefix = "/api/" + resource + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;

        var rest = path[prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0 || slash == rest.Length - 1) return false;
        if (rest.IndexOf('/', slash + 1) >= 0) return false;

        try
        {
            id = Uri.UnescapeDataString(rest[..slash]);
        }
        catch (UriFormatException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(id)) return false;
        action = rest[(slash + 1)..];
        return action.Length > 0;
    }

    private static string BuildSessionCookieHeader(string token) =>
        $"{SessionCookieName}={token}; HttpOnly; SameSite=Strict; Path=/";

    private static string BuildSecurityHeaders(string csp) =>
        "X-Content-Type-Options: nosniff\r\n" +
        "X-Frame-Options: DENY\r\n" +
        "Referrer-Policy: no-referrer\r\n" +
        "Cache-Control: no-store\r\n" +
        $"Content-Security-Policy: {csp}\r\n";

    private async Task WriteBytesWithTimeoutAsync(
        NetworkStream stream,
        ReadOnlyMemory<byte> data,
        CancellationToken ct)
    {
        if (_options.WriteTimeout <= TimeSpan.Zero)
        {
            await stream.WriteAsync(data, ct).ConfigureAwait(false);
            return;
        }

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(_options.WriteTimeout);
        await stream.WriteAsync(data, writeCts.Token).ConfigureAwait(false);
    }

    private async Task FlushWithTimeoutAsync(NetworkStream stream, CancellationToken ct)
    {
        if (_options.WriteTimeout <= TimeSpan.Zero)
        {
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(_options.WriteTimeout);
        await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
    }

    private async Task WriteAndFlushWithTimeoutAsync(
        NetworkStream stream,
        ReadOnlyMemory<byte> data,
        CancellationToken ct)
    {
        if (_options.WriteTimeout <= TimeSpan.Zero)
        {
            await stream.WriteAsync(data, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(_options.WriteTimeout);
        await stream.WriteAsync(data, writeCts.Token).ConfigureAwait(false);
        await stream.FlushAsync(writeCts.Token).ConfigureAwait(false);
    }

    private async Task WriteRedirectAsync(
        NetworkStream stream,
        string location,
        string setCookie,
        CancellationToken ct)
    {
        var response =
            "HTTP/1.1 302 Found\r\n" +
            $"Location: {location}\r\n" +
            $"Set-Cookie: {setCookie}\r\n" +
            "Content-Length: 0\r\n" +
            "Connection: close\r\n" +
            BuildSecurityHeaders(ApiCsp) +
            "\r\n";
        var bytes = Encoding.UTF8.GetBytes(response);
        await WriteAndFlushWithTimeoutAsync(stream, bytes, ct).ConfigureAwait(false);
    }

    private Task WriteMethodNotAllowedAsync(NetworkStream stream, string allow, CancellationToken ct) =>
        WriteJsonResponseAsync(stream, 405, "Method Not Allowed",
            new WebRemoteErrorDto { Error = "不支持的 HTTP 方法", Code = "method_not_allowed" },
            ct,
            extraHeaders: [$"Allow: {allow}"]);

    private Task WriteTooManyRequestsAsync(NetworkStream stream, int retryAfterSeconds, CancellationToken ct) =>
        WriteJsonResponseAsync(stream, 429, "Too Many Requests",
            new WebRemoteErrorDto { Error = $"认证失败次数过多，请在 {retryAfterSeconds} 秒后重试", Code = "rate_limited" },
            ct,
            extraHeaders: [$"Retry-After: {retryAfterSeconds.ToString(CultureInfo.InvariantCulture)}"]);

    private Task WriteJsonResponseAsync<T>(
        NetworkStream stream,
        int statusCode,
        string reason,
        T payload,
        CancellationToken ct,
        string[]? extraHeaders = null) where T : notnull
    {
        var json = ZCodeJson.Serialize(payload);
        return WriteTextResponseAsync(stream, statusCode, reason, "application/json; charset=utf-8",
            json, ApiCsp, extraHeaders, ct);
    }

    private async Task WriteTextResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        string body,
        string csp,
        string[]? extraHeaders,
        CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var sb = new StringBuilder(512);
        sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(bodyBytes.Length).Append("\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append(BuildSecurityHeaders(csp));
        if (extraHeaders is not null)
        {
            foreach (var h in extraHeaders)
            {
                sb.Append(h).Append("\r\n");
            }
        }
        sb.Append("\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await WriteBytesWithTimeoutAsync(stream, headerBytes, ct).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
        {
            await WriteBytesWithTimeoutAsync(stream, bodyBytes, ct).ConfigureAwait(false);
        }
        await FlushWithTimeoutAsync(stream, ct).ConfigureAwait(false);
    }

    private static string GenerateCspNonce()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes);
    }

    private static void ValidateAccessTokenFormat(string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new ArgumentException("访问令牌不能为空", nameof(accessToken));
        if (accessToken.IndexOfAny(['\r', '\n', ';', ' ', '\t']) >= 0)
            throw new ArgumentException("访问令牌包含非法字符", nameof(accessToken));
    }

    private static bool IsValidHttpMethod(string method)
    {
        if (method.Length is < 3 or > 16) return false;
        foreach (var ch in method)
        {
            if (ch is < 'A' or > 'Z') return false;
        }
        return true;
    }

    private static string SanitizeSseToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "message";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.')
                sb.Append(ch);
        }
        return sb.Length == 0 ? "message" : sb.ToString();
    }

    private static string NormalizeRemoteIp(EndPoint? endPoint)
    {
        if (endPoint is not IPEndPoint ipEp) return "unknown";
        var ip = ipEp.Address.IsIPv4MappedToIPv6 ? ipEp.Address.MapToIPv4() : ipEp.Address;
        return ip.ToString();
    }

    private static string ReasonPhrase(int code) => code switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        429 => "Too Many Requests",
        431 => "Request Header Fields Too Large",
        503 => "Service Unavailable",
        _ => "Error",
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        AttachBridge(null);
        await StopAsync().ConfigureAwait(false);
        _connectionSlots.Dispose();
    }

    private sealed class IpRateState
    {
        public Queue<DateTimeOffset> Failures { get; } = new();
        public DateTimeOffset? LockedUntil { get; set; }
        public DateTimeOffset LastActivity { get; set; }
    }

    private sealed class SseClient(Channel<string> channel, CancellationTokenSource cts)
    {
        public Channel<string> Channel { get; } = channel;
        public CancellationTokenSource Cts { get; } = cts;
    }

    private sealed record HttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        Dictionary<string, string> Headers,
        byte[] Body);

    private readonly record struct HttpReadResult(
        HttpRequest? Request,
        int? ErrorStatus,
        string? ErrorMessage,
        string? ErrorCode)
    {
        public static HttpReadResult Ok(HttpRequest request) => new(request, null, null, null);
        public static HttpReadResult Error(int status, string message, string code) => new(null, status, message, code);
    }
}
