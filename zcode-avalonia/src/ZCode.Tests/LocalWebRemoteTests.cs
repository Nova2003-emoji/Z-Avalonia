using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Services.Mock;
using ZCode.Services.WebRemote;
using ZCode.Tests.Support;
using ZCode.ViewModels.Interaction;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Shell;

namespace ZCode.Tests;

/// <summary>
/// Unit and loopback integration tests for Feature 3: Lightweight LAN / Tailscale Local Web Remote Control.
/// Every server test binds loopback on OS-assigned ephemeral port <c>0</c>.
/// </summary>
public sealed class LocalWebRemoteTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "zcode-web-remote-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static WebRemoteSettingsStore CreateTempStore(string dir) =>
        new(Path.Combine(dir, "web-remote.json"), Path.Combine(dir, "web-remote.secrets.json"));

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("X-Content-Type-Options", out var nosniff));
        Assert.Contains("nosniff", nosniff);
        Assert.True(response.Headers.TryGetValues("X-Frame-Options", out var xfo));
        Assert.Contains("DENY", xfo);
        Assert.True(response.Headers.TryGetValues("Referrer-Policy", out var refPol));
        Assert.Contains("no-referrer", refPol);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        Assert.True(response.Headers.TryGetValues("Content-Security-Policy", out var csp));
        Assert.NotEmpty(csp);
    }

    [Fact]
    public async Task Default_service_is_strictly_off_with_zero_sockets_bound()
    {
        var dir = CreateTempDir();
        try
        {
            var store = CreateTempStore(dir);
            await using var service = new LocalWebRemoteService(store);

            var snapshot = service.GetSnapshot();
            Assert.False(snapshot.Enabled);
            Assert.False(snapshot.IsRunning);
            Assert.Equal(WebRemoteBindMode.Loopback, snapshot.BindMode);
            Assert.Equal(WebRemoteConfigState.DefaultPort, snapshot.Port);
            Assert.Null(snapshot.ListeningEndpoint);
            Assert.Equal(0, service.Server.BoundPort);

            await service.StartIfEnabledAsync();
            Assert.False(service.Server.IsRunning);
            Assert.Equal(0, service.Server.BoundPort);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Settings_store_persists_config_and_secret_token_atomically_and_regenerates()
    {
        var dir = CreateTempDir();
        try
        {
            var store = CreateTempStore(dir);
            Assert.False(store.GetConfig().Enabled);
            Assert.Null(store.GetAccessToken());

            // Port bounds validation
            Assert.False(store.SaveConfig(new WebRemoteConfigState { Enabled = true, Port = 80 }, out var errLow));
            Assert.NotNull(errLow);
            Assert.False(store.SaveConfig(new WebRemoteConfigState { Enabled = true, Port = 70000 }, out var errHigh));
            Assert.NotNull(errHigh);

            Assert.True(store.SaveConfig(new WebRemoteConfigState
            {
                Enabled = true,
                BindMode = WebRemoteBindModes.LanAll,
                Port = 19420,
            }, out var saveErr));
            Assert.Null(saveErr);

            Assert.True(store.EnsureAccessToken(out var firstToken, out var tokErr));
            Assert.Null(tokErr);
            Assert.True(firstToken.Length >= 40);
            Assert.DoesNotContain('+', firstToken);
            Assert.DoesNotContain('/', firstToken);
            Assert.DoesNotContain('=', firstToken);

            // On POSIX, secret file must be 0600 (user read/write only).
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(store.SecretsPath);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            // Reload from disk
            var reloaded = CreateTempStore(dir);
            Assert.True(reloaded.GetConfig().Enabled);
            Assert.Equal(WebRemoteBindModes.LanAll, reloaded.GetConfig().BindMode);
            Assert.Equal(19420, reloaded.GetConfig().Port);
            Assert.Equal(firstToken, reloaded.GetAccessToken());

            // Regenerate token
            Assert.True(reloaded.RegenerateAccessToken(out var secondToken, out var regenErr));
            Assert.Null(regenErr);
            Assert.NotEqual(firstToken, secondToken);

            var reloadedAgain = CreateTempStore(dir);
            Assert.Equal(secondToken, reloadedAgain.GetAccessToken());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Local_network_addresses_classify_tailscale_cgnat_and_rfc1918_correctly()
    {
        // RFC 6598 Tailscale CGNAT boundaries: 100.64.0.0/10 -> 100.64.0.0 .. 100.127.255.255
        var tsLow = new IPAddress([100, 64, 0, 1]);
        var tsHigh = new IPAddress([100, 127, 255, 254]);
        var notTsBelow = new IPAddress([100, 63, 255, 255]);
        var notTsAbove = new IPAddress([100, 128, 0, 1]);

        Assert.True(LocalNetworkAddresses.IsTailscaleCgnatIpv4(tsLow));
        Assert.True(LocalNetworkAddresses.IsTailscaleCgnatIpv4(tsHigh));
        Assert.False(LocalNetworkAddresses.IsTailscaleCgnatIpv4(notTsBelow));
        Assert.False(LocalNetworkAddresses.IsTailscaleCgnatIpv4(notTsAbove));

        // RFC 1918 private LAN ranges
        var lan10 = new IPAddress([10, 0, 0, 2]);
        var lan172 = new IPAddress([172, 16, 0, 2]);
        var notLan172 = new IPAddress([172, 32, 0, 1]);
        var lan192 = new IPAddress([192, 168, 0, 2]);
        var publicIp = new IPAddress([198, 51, 100, 1]);

        Assert.True(LocalNetworkAddresses.IsPrivateLanIpv4(lan10));
        Assert.True(LocalNetworkAddresses.IsPrivateLanIpv4(lan172));
        Assert.False(LocalNetworkAddresses.IsPrivateLanIpv4(notLan172));
        Assert.True(LocalNetworkAddresses.IsPrivateLanIpv4(lan192));
        Assert.False(LocalNetworkAddresses.IsPrivateLanIpv4(publicIp));

        // Tailscale mode fails cleanly with clear error when no CGNAT address is detected
        Assert.False(LocalNetworkAddresses.TryResolveBindAddress(
            WebRemoteBindMode.Tailscale,
            out var missingBind,
            out var missingErr,
            addressProvider: () => [lan192]));
        Assert.Null(missingBind);
        Assert.Contains("100.64.0.0/10", missingErr, StringComparison.Ordinal);

        // Tailscale mode succeeds when a CGNAT IP is present
        Assert.True(LocalNetworkAddresses.TryResolveBindAddress(
            WebRemoteBindMode.Tailscale,
            out var tsBind,
            out var tsErr,
            addressProvider: () => [lan192, tsLow]));
        Assert.Equal(tsLow, tsBind);
        Assert.Null(tsErr);

        // Reachable endpoints in LanAll include Tailscale + LAN + Loopback with pairing token
        var endpoints = LocalNetworkAddresses.BuildReachableEndpoints(
            WebRemoteBindMode.LanAll,
            IPAddress.Any,
            18420,
            "tok_sample",
            addressProvider: () => [lan192, tsLow, publicIp]);
        Assert.Equal(3, endpoints.Count);
        Assert.Equal("tailscale", endpoints[0].Kind);
        Assert.Equal("lan", endpoints[1].Kind);
        Assert.Equal("loopback", endpoints[2].Kind);
        Assert.All(endpoints, ep => Assert.Contains("?token=tok_sample", ep.PairingUrl, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Auth_rejects_missing_and_invalid_tokens_and_allows_public_health()
    {
        var bridge = new FakeWebRemoteBridge();
        await using var server = new LocalWebRemoteServer(bridge);
        var token = WebRemoteSettingsStore.GenerateAccessToken();
        await server.StartAsync(IPAddress.Loopback, 0, token, allowEphemeralPort: true);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };

        // Public health check requires no auth and carries security headers
        var healthRes = await http.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);
        AssertSecurityHeaders(healthRes);
        var health = JsonSerializer.Deserialize(
            await healthRes.Content.ReadAsStringAsync(),
            ZCodeJson.Info<WebRemoteHealthDto>());
        Assert.NotNull(health);
        Assert.True(health!.Ok);
        Assert.Equal("ZCode Avalonia", health.App);

        // Missing auth -> 401
        var unauthRes = await http.GetAsync("/api/state");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthRes.StatusCode);
        AssertSecurityHeaders(unauthRes);

        // Wrong Bearer token -> 401
        using var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token-value");
        var badRes = await http.SendAsync(badReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badRes.StatusCode);

        // Valid Bearer token -> 200
        using var okReq = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        okReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var okRes = await http.SendAsync(okReq);
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        AssertSecurityHeaders(okRes);
    }

    [Fact]
    public async Task Pairing_link_sets_httponly_samesite_strict_cookie_and_redirects_to_strip_token()
    {
        var bridge = new FakeWebRemoteBridge();
        await using var server = new LocalWebRemoteServer(bridge);
        var token = WebRemoteSettingsStore.GenerateAccessToken();
        await server.StartAsync(IPAddress.Loopback, 0, token, allowEphemeralPort: true);

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
        using var http = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };

        // Visit pairing link -> 302 Found to / + HttpOnly SameSite=Strict cookie
        var pairRes = await http.GetAsync($"/?token={Uri.EscapeDataString(token)}");
        Assert.Equal(HttpStatusCode.Found, pairRes.StatusCode);
        Assert.Equal("/", pairRes.Headers.Location?.OriginalString);
        AssertSecurityHeaders(pairRes);
        Assert.True(pairRes.Headers.TryGetValues("Set-Cookie", out var cookies));
        var setCookie = Assert.Single(cookies);
        Assert.StartsWith($"{LocalWebRemoteServer.SessionCookieName}=", setCookie, StringComparison.Ordinal);
        Assert.DoesNotContain(token, setCookie, StringComparison.Ordinal);
        Assert.Contains("HttpOnly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SameSite=Strict", setCookie, StringComparison.OrdinalIgnoreCase);
        var pairCookiePair = setCookie.Split(';', 2)[0];

        // Root HTML page has strict CSP nonce and zero external CDN links
        var htmlRes = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, htmlRes.StatusCode);
        AssertSecurityHeaders(htmlRes);
        var html = await htmlRes.Content.ReadAsStringAsync();
        Assert.Contains("ZCode Local Web Remote", html, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("__ZCODE_CSP_NONCE__", html, StringComparison.Ordinal);

        // Opaque session cookie authenticates /api/state
        using var stateReq = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        stateReq.Headers.Add("Cookie", pairCookiePair);
        var stateRes = await http.SendAsync(stateReq);
        Assert.Equal(HttpStatusCode.OK, stateRes.StatusCode);

        // Login issues a fresh opaque session cookie; logout clears AND revokes it server-side
        var loginBody = ZCodeJson.Serialize(new WebRemoteAuthLoginRequest { Token = token });
        var loginRes = await http.PostAsync("/api/auth/login",
            new StringContent(loginBody, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
        Assert.True(loginRes.Headers.TryGetValues("Set-Cookie", out var loginCookies));
        var loginSetCookie = Assert.Single(loginCookies);
        Assert.Contains("HttpOnly", loginSetCookie, StringComparison.OrdinalIgnoreCase);
        var loginCookiePair = loginSetCookie.Split(';', 2)[0];

        using var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
        logoutReq.Headers.Add("Cookie", loginCookiePair);
        logoutReq.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        var logoutRes = await http.SendAsync(logoutReq);
        Assert.Equal(HttpStatusCode.OK, logoutRes.StatusCode);
        Assert.True(logoutRes.Headers.TryGetValues("Set-Cookie", out var logoutCookies));
        Assert.Contains("Max-Age=0", Assert.Single(logoutCookies), StringComparison.OrdinalIgnoreCase);

        // Reusing the logged-out session cookie must be rejected with 401
        using var revokedReq = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        revokedReq.Headers.Add("Cookie", loginCookiePair);
        var revokedRes = await http.SendAsync(revokedReq);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedRes.StatusCode);
    }

    [Fact]
    public async Task Brute_force_rate_limiter_locks_out_ip_after_repeated_bad_attempts()
    {
        var bridge = new FakeWebRemoteBridge();
        var options = new LocalWebRemoteServerOptions
        {
            RateLimitMaxFailures = 3,
            RateLimitWindow = TimeSpan.FromSeconds(60),
            RateLimitLockout = TimeSpan.FromSeconds(60),
        };
        await using var server = new LocalWebRemoteServer(bridge, options);
        var token = WebRemoteSettingsStore.GenerateAccessToken();
        await server.StartAsync(IPAddress.Loopback, 0, token, allowEphemeralPort: true);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
        var badLogin = ZCodeJson.Serialize(new WebRemoteAuthLoginRequest { Token = "bad-guess" });

        // Attempts 1 & 2 -> 401
        for (int i = 0; i < 2; i++)
        {
            var r = await http.PostAsync("/api/auth/login", new StringContent(badLogin, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        }

        // Attempt 3 hits threshold -> 429 Too Many Requests with Retry-After
        var lockedRes = await http.PostAsync("/api/auth/login", new StringContent(badLogin, Encoding.UTF8, "application/json"));
        Assert.Equal((HttpStatusCode)429, lockedRes.StatusCode);
        Assert.True(lockedRes.Headers.TryGetValues("Retry-After", out _));

        // Even valid token is rejected with 429 during active lockout
        using var validReq = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        validReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var stillLocked = await http.SendAsync(validReq);
        Assert.Equal((HttpStatusCode)429, stillLocked.StatusCode);
    }

    [Fact]
    public async Task Full_http_and_sse_round_trip_delivers_state_messages_actions_and_live_events()
    {
        var bridge = new FakeWebRemoteBridge();
        var options = new LocalWebRemoteServerOptions
        {
            SseKeepAliveInterval = TimeSpan.FromMilliseconds(200),
        };
        await using var server = new LocalWebRemoteServer(bridge, options);
        var token = WebRemoteSettingsStore.GenerateAccessToken();
        await server.StartAsync(IPAddress.Loopback, 0, token, allowEphemeralPort: true);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // 1. GET /api/state
        var stateJson = await http.GetStringAsync("/api/state");
        var state = JsonSerializer.Deserialize(stateJson, ZCodeJson.Info<WebRemoteStateDto>());
        Assert.NotNull(state);
        Assert.Equal("sess_1", state!.ActiveSessionId);
        Assert.Single(state.Projects);
        Assert.Single(state.Sessions);
        Assert.Single(state.PendingPermissions);

        // 2. GET /api/sessions/{id}/messages
        var msgsJson = await http.GetStringAsync("/api/sessions/sess_1/messages");
        var msgs = JsonSerializer.Deserialize(msgsJson, ZCodeJson.Info<WebRemoteMessagesResponseDto>());
        Assert.NotNull(msgs);
        Assert.Equal(2, msgs!.Messages.Length);

        // 3. POST /api/sessions/{id}/send
        var sendPayload = ZCodeJson.Serialize(new WebRemoteSendRequestDto { Text = "hello from phone" });
        var sendRes = await http.PostAsync("/api/sessions/sess_1/send",
            new StringContent(sendPayload, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, sendRes.StatusCode);
        var sendDto = JsonSerializer.Deserialize(await sendRes.Content.ReadAsStringAsync(),
            ZCodeJson.Info<WebRemoteSendResponseDto>());
        Assert.True(sendDto!.Accepted);
        Assert.Equal("hello from phone", bridge.LastSentText);

        // 4. POST /api/sessions/{id}/interrupt
        var intRes = await http.PostAsync("/api/sessions/sess_1/interrupt", new StringContent(string.Empty));
        Assert.Equal(HttpStatusCode.OK, intRes.StatusCode);
        Assert.Equal("sess_1", bridge.LastInterruptedSessionId);

        // 5. POST /api/permissions/{id}/respond
        var permPayload = ZCodeJson.Serialize(new WebRemotePermissionRespondRequestDto { Decision = "allow_once" });
        var permRes = await http.PostAsync("/api/permissions/perm_1/respond",
            new StringContent(permPayload, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, permRes.StatusCode);
        var permDto = JsonSerializer.Deserialize(await permRes.Content.ReadAsStringAsync(),
            ZCodeJson.Info<WebRemotePermissionRespondResponseDto>());
        Assert.True(permDto!.Resolved);
        Assert.Equal("allow_once", bridge.LastPermissionDecision);

        // 6. GET /api/events (SSE stream: connected comment + live event + keepalive ping)
        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        using var sseRes = await http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, sseRes.StatusCode);
        Assert.Equal("text/event-stream", sseRes.Content.Headers.ContentType?.MediaType);
        AssertSecurityHeaders(sseRes);

        await using var sseStream = await sseRes.Content.ReadAsStreamAsync(sseCts.Token);
        using var reader = new StreamReader(sseStream, Encoding.UTF8);

        var firstLine = await reader.ReadLineAsync(sseCts.Token);
        Assert.Equal(": connected", firstLine);
        Assert.Equal(1, server.ConnectedSseClients);

        // Push a live delta from the bridge
        bridge.Emit(new WebRemoteSseEventDto
        {
            Type = "session_delta",
            SessionId = "sess_1",
            PartId = "p_live",
            Delta = "streaming chunk",
        });

        var sawEvent = false;
        var sawPing = false;
        while (!sseCts.IsCancellationRequested && (!sawEvent || !sawPing))
        {
            var line = await reader.ReadLineAsync(sseCts.Token);
            if (line is null) break;
            if (line.StartsWith("data: ", StringComparison.Ordinal) && line.Contains("streaming chunk", StringComparison.Ordinal))
            {
                sawEvent = true;
            }
            else if (line == ": ping")
            {
                sawPing = true;
            }
        }

        Assert.True(sawEvent, "Expected live SSE delta event");
        Assert.True(sawPing, "Expected periodic SSE keepalive ping");

        // Regenerating token disconnects existing SSE client and invalidates old token
        var newToken = WebRemoteSettingsStore.GenerateAccessToken();
        server.UpdateAccessToken(newToken);
        var oldTokenRes = await http.GetAsync("/api/state");
        Assert.Equal(HttpStatusCode.Unauthorized, oldTokenRes.StatusCode);

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", newToken);
        var newTokenRes = await http.GetAsync("/api/state");
        Assert.Equal(HttpStatusCode.OK, newTokenRes.StatusCode);
    }

    [Fact]
    public async Task Security_limits_reject_oversized_body_oversized_headers_and_malformed_http_and_stop_releases_port()
    {
        var bridge = new FakeWebRemoteBridge();
        var options = new LocalWebRemoteServerOptions
        {
            MaxHeaderBytes = 2048,
            MaxBodyBytes = 1024,
        };
        await using var server = new LocalWebRemoteServer(bridge, options);
        var token = WebRemoteSettingsStore.GenerateAccessToken();
        await server.StartAsync(IPAddress.Loopback, 0, token, allowEphemeralPort: true);
        var port = server.BoundPort;

        // 1. Malformed HTTP request line -> 400 Bad Request
        var malformedStatus = await SendRawHttpAsync(port, "NOT_A_VALID_REQUEST_LINE\r\n\r\n");
        Assert.Contains("400 Bad Request", malformedStatus, StringComparison.Ordinal);

        // 2. Oversized body Content-Length -> 413 Payload Too Large
        var bigBodyReq =
            $"POST /api/sessions/sess_1/send HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: Bearer {token}\r\nContent-Length: 4096\r\n\r\n";
        var oversizedBodyStatus = await SendRawHttpAsync(port, bigBodyReq);
        Assert.Contains("413 Payload Too Large", oversizedBodyStatus, StringComparison.Ordinal);

        // 3. Oversized headers -> 431 Request Header Fields Too Large
        var bigHeader = new string('A', 3000);
        var bigHeaderReq = $"GET /api/health HTTP/1.1\r\nHost: 127.0.0.1\r\nX-Pad: {bigHeader}\r\n\r\n";
        var oversizedHeaderStatus = await SendRawHttpAsync(port, bigHeaderReq);
        Assert.Contains("431 Request Header Fields Too Large", oversizedHeaderStatus, StringComparison.Ordinal);

        // 4. Graceful stop releases TCP port immediately
        await server.StopAsync();
        Assert.False(server.IsRunning);

        var probe = new TcpListener(IPAddress.Loopback, port);
        probe.Start();
        probe.Stop();
    }

    [Fact]
    public async Task Server_enforces_http_method_chunked_rejection_missing_host_and_sse_client_cap()
    {
        var bridge = new FakeWebRemoteBridge();
        var options = new LocalWebRemoteServerOptions { MaxSseClients = 1 };
        await using var server = new LocalWebRemoteServer(bridge, options);
        var token = WebRemoteSettingsStore.GenerateAccessToken();
        await server.StartAsync(IPAddress.Loopback, 0, token, allowEphemeralPort: true);
        var port = server.BoundPort;

        // HTTP/1.1 without Host header -> 400
        var noHost = await SendRawHttpAsync(port, "GET /api/health HTTP/1.1\r\n\r\n");
        Assert.Contains("400 Bad Request", noHost, StringComparison.Ordinal);

        // Unsupported Transfer-Encoding -> 400
        var chunked = await SendRawHttpAsync(port,
            $"POST /api/auth/login HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\n\r\n");
        Assert.Contains("400 Bad Request", chunked, StringComparison.Ordinal);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Wrong method on /api/health -> 405 Method Not Allowed
        var wrongMethod = await http.PostAsync("/api/health", new StringContent(string.Empty));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrongMethod.StatusCode);

        // SSE client cap = 1: first client connects, second client gets 503
        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var firstReq = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        using var firstRes = await http.SendAsync(firstReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, firstRes.StatusCode);

        using var secondReq = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        using var secondRes = await http.SendAsync(secondReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, secondRes.StatusCode);
    }

    [Fact]
    public void Permission_decision_mapper_handles_standard_decisions_aliases_and_fallback_deny()
    {
        var reqWithAlways = new PermissionRequest(
            "int_1",
            "req_1",
            PermissionKind.Permission,
            "sess_1",
            "shell",
            "medium",
            "Run command?",
            [
                new PermissionOption("opt_once", "允许一次", "allow_once"),
                new PermissionOption("opt_always", "始终允许", "allow_always"),
                new PermissionOption("opt_deny", "拒绝", "deny"),
            ],
            null);

        Assert.Equal(("opt_once", false), DesktopWebRemoteBridge.MapDecisionToOption(reqWithAlways, "allow_once"));
        Assert.Equal(("opt_always", false), DesktopWebRemoteBridge.MapDecisionToOption(reqWithAlways, "allow_session"));
        Assert.Equal(("opt_always", false), DesktopWebRemoteBridge.MapDecisionToOption(reqWithAlways, "allow_always"));
        Assert.Equal(("opt_deny", false), DesktopWebRemoteBridge.MapDecisionToOption(reqWithAlways, "deny"));
        Assert.Equal(("opt_once", false), DesktopWebRemoteBridge.MapDecisionToOption(reqWithAlways, "opt_once"));
        Assert.Throws<ArgumentException>(() => DesktopWebRemoteBridge.MapDecisionToOption(reqWithAlways, "invalid_choice"));

        // Request without explicit deny option falls back to CancelAsDeny = true
        var reqNoDeny = new PermissionRequest(
            "int_2",
            "req_2",
            PermissionKind.Permission,
            "sess_1",
            "shell",
            "low",
            "Allow?",
            [new PermissionOption("opt_once", "允许一次", "allow_once")],
            null);
        Assert.Equal((null, true), DesktopWebRemoteBridge.MapDecisionToOption(reqNoDeny, "deny"));
    }

    [Fact]
    public async Task Desktop_bridge_synchronizes_live_session_and_permission_approval_with_main_viewmodel()
    {
        var dir = CreateTempDir();
        try
        {
            await using var stack = await MockStack.CreateAsync(new MockHostOptions
            {
                Realtime = false,
                SeedMessages = 2,
                StreamChunks = 2,
                PromptPermissionOnFirstSend = true,
            });
            var store = CreateTempStore(dir);
            await using var webRemote = new LocalWebRemoteService(store);

            // Presenter that keeps the desktop modal open until answered inline (simulating real user waiting at desk).
            var pendingPresenter = new WaitingPermissionPresenter();
            using var main = new MainViewModel(
                new CoreHostServices(stack.Host, stack.Projects, stack.Tasks, stack.Sessions, stack.Interactions, stack.AuthModels),
                pendingPresenter,
                settings: new SettingsFeatureServices(LocalWebRemote: webRemote),
                layoutPath: Path.Combine(dir, "layout.json"));

            await main.EnsureInitializedAsync();
            Assert.False(webRemote.Server.IsRunning); // Strictly off by default!

            var (started, startErr) = await webRemote.ApplySettingsAsync(
                enabled: true,
                bindMode: WebRemoteBindMode.Loopback,
                port: 0,
                allowEphemeralPort: true);
            Assert.True(started, startErr);
            Assert.True(webRemote.Server.IsRunning);

            var snap = webRemote.GetSnapshot();
            Assert.NotNull(snap.AccessToken);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{webRemote.Server.BoundPort}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", snap.AccessToken);

            // Check live desktop state via HTTP
            var state = JsonSerializer.Deserialize(await http.GetStringAsync("/api/state"),
                ZCodeJson.Info<WebRemoteStateDto>())!;
            Assert.True(state.Connected);
            Assert.False(string.IsNullOrWhiteSpace(state.ActiveSessionId));
            var sid = state.ActiveSessionId!;

            // Send a message from the Web Remote -> triggers MockHostTransport's permission prompt on first send
            var sendBody = ZCodeJson.Serialize(new WebRemoteSendRequestDto { Text = "run diagnostics" });
            var sendRes = await http.PostAsync($"/api/sessions/{Uri.EscapeDataString(sid)}/send",
                new StringContent(sendBody, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, sendRes.StatusCode);

            // Wait until the permission prompt arrives in InteractionCoordinator & desktop PendingApproval
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            WebRemoteStateDto? stateWithPerm = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                stateWithPerm = JsonSerializer.Deserialize(await http.GetStringAsync("/api/state"),
                    ZCodeJson.Info<WebRemoteStateDto>())!;
                if (stateWithPerm.PendingPermissions.Length > 0 && main.PendingApproval is not null) break;
                await Task.Delay(25);
            }

            Assert.NotNull(stateWithPerm);
            var perm = Assert.Single(stateWithPerm!.PendingPermissions);
            Assert.NotNull(main.PendingApproval);

            // Approve permission from the Web Remote -> must synchronize and resolve on desktop too!
            var approveBody = ZCodeJson.Serialize(new WebRemotePermissionRespondRequestDto { Decision = "allow_once" });
            var approveRes = await http.PostAsync($"/api/permissions/{Uri.EscapeDataString(perm.RequestId)}/respond",
                new StringContent(approveBody, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, approveRes.StatusCode);

            var resolveDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < resolveDeadline && main.PermissionPromptsResolved == 0)
            {
                await Task.Delay(20);
            }

            Assert.True(main.PermissionPromptsResolved >= 1);
            Assert.Null(main.PendingApproval);

            // Interrupt endpoint also round-trips cleanly
            var interruptRes = await http.PostAsync($"/api/sessions/{Uri.EscapeDataString(sid)}/interrupt",
                new StringContent(string.Empty));
            Assert.Equal(HttpStatusCode.OK, interruptRes.StatusCode);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalWebRemoteViewModel_validates_port_toggles_and_copies_endpoints()
    {
        var dir = CreateTempDir();
        try
        {
            var store = CreateTempStore(dir);
            await using var service = new LocalWebRemoteService(
                store,
                addressProvider: () => [new IPAddress([100, 64, 1, 10]), new IPAddress([192, 168, 10, 5])]);
            using var vm = new LocalWebRemoteViewModel(service);

            Assert.True(vm.IsAvailable);
            Assert.False(vm.Enabled);
            Assert.False(vm.IsRunning);
            Assert.Equal("已停止", vm.StatusBadgeText);

            // Reject out-of-range port
            vm.PortText = "80";
            await vm.ApplyAndRestartAsync();
            Assert.True(vm.HasError);
            Assert.False(vm.IsRunning);

            // Enable on a valid port via service with ephemeral check or high port
            var ephemeralProbe = new TcpListener(IPAddress.Loopback, 0);
            ephemeralProbe.Start();
            var freePort = ((IPEndPoint)ephemeralProbe.LocalEndpoint).Port;
            ephemeralProbe.Stop();

            vm.SelectedBindMode = WebRemoteBindModes.Loopback;
            vm.PortText = freePort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            vm.Enabled = true;

            var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (!vm.IsRunning && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.True(vm.IsRunning);
            Assert.Equal("运行中", vm.StatusBadgeText);
            Assert.True(vm.HasToken);
            Assert.StartsWith("••••", vm.DisplayTokenText, StringComparison.Ordinal);

            vm.ToggleTokenVisibility();
            Assert.True(vm.IsTokenVisible);
            Assert.DoesNotContain("••••", vm.DisplayTokenText, StringComparison.Ordinal);

            string? copied = null;
            vm.ClipboardTextRequested += text => copied = text;
            var ep = Assert.Single(vm.Endpoints);
            vm.CopyPairingUrl(ep);
            Assert.Equal(ep.PairingUrl, copied);

            var oldToken = vm.DisplayTokenText;
            await vm.RegenerateTokenAsync();
            Assert.NotEqual(oldToken, vm.DisplayTokenText);

            vm.Enabled = false;
            var stopDeadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while ((vm.IsRunning || vm.IsBusy) && DateTimeOffset.UtcNow < stopDeadline)
            {
                await Task.Delay(20);
            }
            Assert.False(vm.IsRunning);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<string> SendRawHttpAsync(int port, string rawRequest)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = client.GetStream();
        var bytes = Encoding.ASCII.GetBytes(rawRequest);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();

        using var ms = new MemoryStream();
        var buf = new byte[4096];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buf, cts.Token);
                if (read <= 0) break;
                ms.Write(buf, 0, read);
                if (ms.Length > 1024) break;
            }
        }
        catch (OperationCanceledException)
        {
            // Return whatever response headers were written.
        }
        catch (IOException) when (ms.Length > 0)
        {
            // On Windows, closing a socket with unread oversized request bytes emits TCP RST
            // immediately after the 413/431 response headers have already been delivered.
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public async Task Security_hardening_rejects_dns_rebinding_csrf_non_json_cookie_post_and_bad_query()
    {
        var bridge = new FakeWebRemoteBridge();
        await using var server = new LocalWebRemoteServer(bridge);
        var token = WebRemoteSettingsStore.GenerateAccessToken();
        await server.StartAsync(IPAddress.Loopback, 0, token, allowEphemeralPort: true);
        var port = server.BoundPort;

        // 1. DNS rebinding / untrusted Host -> 403 Forbidden
        var badHost = await SendRawHttpAsync(port,
            $"GET /api/health HTTP/1.1\r\nHost: evil.attacker.example:{port}\r\n\r\n");
        Assert.Contains("403 Forbidden", badHost, StringComparison.Ordinal);
        Assert.Contains("invalid_host", badHost, StringComparison.Ordinal);

        // 2. Malformed percent-encoding in query string -> 400 Bad Request (no abrupt drop)
        var badQuery = await SendRawHttpAsync(port,
            $"GET /?token=%ZZ HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n");
        Assert.Contains("400 Bad Request", badQuery, StringComparison.Ordinal);
        Assert.Contains("invalid_query", badQuery, StringComparison.Ordinal);

        // Obtain a real opaque session cookie via /api/auth/login
        using var http = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
        };
        var loginRes = await http.PostAsync("/api/auth/login",
            new StringContent(ZCodeJson.Serialize(new WebRemoteAuthLoginRequest { Token = token }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
        var sessionCookie = Assert.Single(loginRes.Headers.GetValues("Set-Cookie")).Split(';', 2)[0];

        // 3. Cross-port same-site CSRF via Sec-Fetch-Site: same-site -> 403 Forbidden
        var sameSitePost = await SendRawHttpAsync(port,
            $"POST /api/sessions/sess_1/interrupt HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Cookie: {sessionCookie}\r\n" +
            "Sec-Fetch-Site: same-site\r\n" +
            "Content-Type: application/json\r\n" +
            "Content-Length: 2\r\n\r\n{}");
        Assert.Contains("403 Forbidden", sameSitePost, StringComparison.Ordinal);
        Assert.Contains("csrf_rejected", sameSitePost, StringComparison.Ordinal);

        // 4. Cross-port Origin mismatch -> 403 Forbidden
        var crossPortOrigin = await SendRawHttpAsync(port,
            $"POST /api/sessions/sess_1/interrupt HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Origin: http://127.0.0.1:{(port == 3000 ? 3001 : 3000)}\r\n" +
            $"Cookie: {sessionCookie}\r\n" +
            "Content-Type: application/json\r\n" +
            "Content-Length: 2\r\n\r\n{}");
        Assert.Contains("403 Forbidden", crossPortOrigin, StringComparison.Ordinal);
        Assert.Contains("csrf_rejected", crossPortOrigin, StringComparison.Ordinal);

        // 5. Cookie-authenticated POST with non-JSON Content-Type -> 415 Unsupported Media Type
        var formPost = await SendRawHttpAsync(port,
            $"POST /api/sessions/sess_1/interrupt HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Origin: http://127.0.0.1:{port}\r\n" +
            $"Cookie: {sessionCookie}\r\n" +
            "Content-Type: text/plain\r\n" +
            "Content-Length: 0\r\n\r\n");
        Assert.Contains("415 Unsupported Media Type", formPost, StringComparison.Ordinal);

        // 6. Cookie-authenticated same-origin JSON POST -> 200 OK
        var okCookiePost = await SendRawHttpAsync(port,
            $"POST /api/sessions/sess_1/interrupt HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Origin: http://127.0.0.1:{port}\r\n" +
            "Sec-Fetch-Site: same-origin\r\n" +
            $"Cookie: {sessionCookie}\r\n" +
            "Content-Type: application/json\r\n" +
            "Content-Length: 2\r\n\r\n{}");
        Assert.Contains("200 OK", okCookiePost, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sse_releases_short_http_slot_and_enforces_per_ip_sse_limit()
    {
        var bridge = new FakeWebRemoteBridge();
        var options = new LocalWebRemoteServerOptions
        {
            MaxConcurrentConnections = 1,
            MaxConcurrentConnectionsPerIp = 1,
            MaxSseClients = 4,
            MaxSseClientsPerIp = 1,
        };
        await using var server = new LocalWebRemoteServer(bridge, options);
        var token = WebRemoteSettingsStore.GenerateAccessToken();
        await server.StartAsync(IPAddress.Loopback, 0, token, allowEphemeralPort: true);

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.BoundPort}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sseRes = await http.SendAsync(
            new HttpRequestMessage(HttpMethod.Get, "/api/events"),
            HttpCompletionOption.ResponseHeadersRead,
            sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, sseRes.StatusCode);

        await using var sseStream = await sseRes.Content.ReadAsStreamAsync(sseCts.Token);
        using var reader = new StreamReader(sseStream, Encoding.UTF8);
        Assert.Equal(": connected", await reader.ReadLineAsync(sseCts.Token));

        // Even with MaxConcurrentConnections=1, regular HTTP requests still succeed because SSE released the short slot.
        var healthRes = await http.GetAsync("/api/health", sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);

        // Second SSE from same IP is rejected by MaxSseClientsPerIp=1 even though MaxSseClients=4.
        var secondSse = await http.GetAsync("/api/events", sseCts.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, secondSse.StatusCode);
    }

    private sealed class FakeWebRemoteBridge : ILocalWebRemoteBridge
    {
        public event Action<WebRemoteSseEventDto>? EventRaised;

        public string? LastSentText { get; private set; }
        public string? LastInterruptedSessionId { get; private set; }
        public string? LastPermissionDecision { get; private set; }

        public void Emit(WebRemoteSseEventDto dto) => EventRaised?.Invoke(dto);

        public Task<WebRemoteStateDto> GetStateAsync(CancellationToken ct = default) =>
            Task.FromResult(new WebRemoteStateDto
            {
                App = "ZCode Avalonia",
                Connected = true,
                ActiveSessionId = "sess_1",
                IsStreaming = false,
                Projects =
                [
                    new WebRemoteProjectDto { Id = "proj_1", Name = "Demo Project", PrimaryRoot = "/workspace/demo" },
                ],
                Sessions =
                [
                    new WebRemoteSessionSummaryDto
                    {
                        SessionId = "sess_1",
                        ProjectId = "proj_1",
                        Title = "Demo Session",
                        Phase = "idle",
                        IsActive = true,
                    },
                ],
                PendingPermissions =
                [
                    new WebRemotePendingPermissionDto
                    {
                        RequestId = "perm_1",
                        SessionId = "sess_1",
                        Kind = "permission",
                        ToolName = "shell",
                        RiskLevel = "medium",
                        Question = "Allow running unit tests?",
                        Options =
                        [
                            new WebRemotePermissionOptionDto { OptionId = "allow_once", Label = "允许一次", Kind = "allow_once" },
                            new WebRemotePermissionOptionDto { OptionId = "allow_session", Label = "本会话允许", Kind = "allow_session" },
                            new WebRemotePermissionOptionDto { OptionId = "deny", Label = "拒绝", Kind = "deny" },
                        ],
                    },
                ],
            });

        public Task<WebRemoteMessagesResponseDto?> GetSessionMessagesAsync(
            string sessionId,
            int limit = 100,
            CancellationToken ct = default)
        {
            if (sessionId != "sess_1") return Task.FromResult<WebRemoteMessagesResponseDto?>(null);
            return Task.FromResult<WebRemoteMessagesResponseDto?>(new WebRemoteMessagesResponseDto
            {
                SessionId = "sess_1",
                Title = "Demo Session",
                IsStreaming = false,
                Messages =
                [
                    new WebRemoteMessageDto { PartId = "m1", Role = "user", Kind = "text", Text = "hi" },
                    new WebRemoteMessageDto { PartId = "m2", Role = "assistant", Kind = "text", Text = "hello!" },
                ],
            });
        }

        public Task<WebRemoteSendResponseDto> SendMessageAsync(
            string sessionId,
            string text,
            CancellationToken ct = default)
        {
            LastSentText = text;
            return Task.FromResult(new WebRemoteSendResponseDto
            {
                Accepted = true,
                TurnId = "turn_1",
                SessionId = sessionId,
            });
        }

        public Task<WebRemoteInterruptResponseDto> InterruptSessionAsync(
            string sessionId,
            CancellationToken ct = default)
        {
            LastInterruptedSessionId = sessionId;
            return Task.FromResult(new WebRemoteInterruptResponseDto
            {
                Interrupted = true,
                SessionId = sessionId,
            });
        }

        public Task<WebRemotePermissionRespondResponseDto> RespondPermissionAsync(
            string requestId,
            string decision,
            CancellationToken ct = default)
        {
            LastPermissionDecision = decision;
            return Task.FromResult(new WebRemotePermissionRespondResponseDto
            {
                Resolved = true,
                RequestId = requestId,
                OptionId = decision,
            });
        }
    }

    private sealed class WaitingPermissionPresenter : IInteractionPresenter, IClosableInteractionPresenter
    {
        private TaskCompletionSource<InteractionDecision?>? _pending;

        public Task<InteractionDecision?> ShowPermissionAsync(PermissionDialogViewModel viewModel, CancellationToken ct = default)
        {
            _pending = new TaskCompletionSource<InteractionDecision?>(TaskCreationOptions.RunContinuationsAsynchronously);
            return _pending.Task;
        }

        public Task<InteractionDecision?> ShowAskUserAsync(AskUserViewModel viewModel, CancellationToken ct = default) =>
            Task.FromResult<InteractionDecision?>(null);

        public Task<string?> ShowRenameAsync(string currentTitle, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<string?> ShowSearchAsync(string initialQuery, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<bool> ConfirmOpenWorkspaceAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task ShowMessageAsync(string title, string message, CancellationToken ct = default) =>
            Task.CompletedTask;

        public void ClosePending() => _pending?.TrySetResult(null);
    }
}
