using System.Net;
using ZCode.Domain.Models;
using ZCode.Rpc;

namespace ZCode.Services.WebRemote;

/// <summary>Live status snapshot exposed to the desktop Settings UI.</summary>
public sealed record LocalWebRemoteStatusSnapshot(
    bool Enabled,
    bool IsRunning,
    WebRemoteBindMode BindMode,
    int Port,
    string? ListeningEndpoint,
    int ConnectedClients,
    string? AccessToken,
    IReadOnlyList<WebRemoteEndpointInfo> Endpoints,
    string? LastError);

/// <summary>
/// Application-level coordinator combining <see cref="WebRemoteSettingsStore"/>,
/// <see cref="LocalNetworkAddresses"/>, and <see cref="LocalWebRemoteServer"/>.
/// Default state is strictly OFF: constructing this service binds zero sockets and spawns zero
/// background loops until the user explicitly enables it.
/// </summary>
public sealed class LocalWebRemoteService : IAsyncDisposable
{
    private readonly WebRemoteSettingsStore _store;
    private readonly LocalWebRemoteServer _server;
    private readonly Func<IEnumerable<IPAddress>>? _addressProvider;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private string? _lastError;
    private int _disposed;

    public LocalWebRemoteService(
        WebRemoteSettingsStore? store = null,
        LocalWebRemoteServerOptions? serverOptions = null,
        IRpcLogger? logger = null,
        Func<IEnumerable<IPAddress>>? addressProvider = null)
    {
        _store = store ?? new WebRemoteSettingsStore();
        _addressProvider = addressProvider;
        _server = new LocalWebRemoteServer(null, serverOptions, logger);
        _server.StateChanged += OnServerStateChanged;
    }

    public event Action? StatusChanged;

    public WebRemoteSettingsStore Store => _store;

    public LocalWebRemoteServer Server => _server;

    public void AttachBridge(ILocalWebRemoteBridge? bridge) => _server.AttachBridge(bridge);

    public LocalWebRemoteStatusSnapshot GetSnapshot()
    {
        var cfg = _store.GetConfig();
        var mode = WebRemoteBindModes.Parse(cfg.BindMode);
        var token = _store.GetAccessToken();
        var isRunning = _server.IsRunning;
        var boundIp = _server.BoundAddress;
        var port = isRunning && _server.BoundPort > 0 ? _server.BoundPort : cfg.Port;
        var listeningEndpoint = isRunning && boundIp is not null
            ? $"{boundIp}:{port}"
            : null;
        var endpoints = LocalNetworkAddresses.BuildReachableEndpoints(
            mode,
            isRunning ? boundIp : null,
            port,
            token,
            _addressProvider);

        return new LocalWebRemoteStatusSnapshot(
            Enabled: cfg.Enabled,
            IsRunning: isRunning,
            BindMode: mode,
            Port: port,
            ListeningEndpoint: listeningEndpoint,
            ConnectedClients: _server.ConnectedSseClients,
            AccessToken: token,
            Endpoints: endpoints,
            LastError: _lastError);
    }

    /// <summary>
    /// Start the server on app launch ONLY if the user previously opted in (<c>Enabled == true</c>).
    /// When disabled (the default), does nothing and opens zero sockets.
    /// </summary>
    public async Task StartIfEnabledAsync(CancellationToken ct = default)
    {
        var cfg = _store.GetConfig();
        if (!cfg.Enabled) return;

        await ApplySettingsAsync(
            enabled: true,
            bindMode: WebRemoteBindModes.Parse(cfg.BindMode),
            port: cfg.Port,
            allowEphemeralPort: false,
            ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Persist configuration and start, restart, or stop the local HTTP/SSE server accordingly.
    /// </summary>
    public async Task<(bool Ok, string? Error)> ApplySettingsAsync(
        bool enabled,
        WebRemoteBindMode bindMode,
        int port,
        bool allowEphemeralPort = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!allowEphemeralPort && !WebRemoteSettingsStore.IsValidPort(port))
            {
                _lastError = $"端口必须在 {WebRemoteConfigState.MinPort}–{WebRemoteConfigState.MaxPort} 之间";
                StatusChanged?.Invoke();
                return (false, _lastError);
            }

            if (!enabled)
            {
                await _server.StopAsync().ConfigureAwait(false);
                _lastError = null;
                var disabledConfig = new WebRemoteConfigState
                {
                    Enabled = false,
                    BindMode = WebRemoteBindModes.ToWireValue(bindMode),
                    Port = allowEphemeralPort && port == 0 ? WebRemoteConfigState.DefaultPort : port,
                };
                if (!_store.SaveConfig(disabledConfig, out var saveErr))
                {
                    _lastError = saveErr;
                    StatusChanged?.Invoke();
                    return (false, saveErr);
                }

                StatusChanged?.Invoke();
                return (true, null);
            }

            if (!LocalNetworkAddresses.TryResolveBindAddress(bindMode, out var bindIp, out var bindErr, _addressProvider)
                || bindIp is null)
            {
                await _server.StopAsync().ConfigureAwait(false);
                _lastError = bindErr;
                // Keep Enabled=false persisted so a failed Tailscale bind doesn't leave a broken auto-start state.
                _store.SaveConfig(new WebRemoteConfigState
                {
                    Enabled = false,
                    BindMode = WebRemoteBindModes.ToWireValue(bindMode),
                    Port = allowEphemeralPort && port == 0 ? WebRemoteConfigState.DefaultPort : port,
                }, out _);
                StatusChanged?.Invoke();
                return (false, bindErr);
            }

            if (!_store.EnsureAccessToken(out var token, out var tokenErr))
            {
                await _server.StopAsync().ConfigureAwait(false);
                _lastError = tokenErr;
                StatusChanged?.Invoke();
                return (false, tokenErr);
            }

            try
            {
                await _server.StartAsync(bindIp, port, token, allowEphemeralPort, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _lastError = $"无法监听 {bindIp}:{port}：{ex.Message}";
                _store.SaveConfig(new WebRemoteConfigState
                {
                    Enabled = false,
                    BindMode = WebRemoteBindModes.ToWireValue(bindMode),
                    Port = allowEphemeralPort && port == 0 ? WebRemoteConfigState.DefaultPort : port,
                }, out _);
                StatusChanged?.Invoke();
                return (false, _lastError);
            }

            var persistedPort = allowEphemeralPort && port == 0 ? _server.BoundPort : port;
            if (!WebRemoteSettingsStore.IsValidPort(persistedPort))
            {
                persistedPort = WebRemoteConfigState.DefaultPort;
            }

            if (!_store.SaveConfig(new WebRemoteConfigState
            {
                Enabled = true,
                BindMode = WebRemoteBindModes.ToWireValue(bindMode),
                Port = persistedPort,
            }, out var cfgErr))
            {
                _lastError = cfgErr;
                StatusChanged?.Invoke();
                return (false, cfgErr);
            }

            _lastError = null;
            StatusChanged?.Invoke();
            return (true, null);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>Generate and persist a new 256-bit access token, revoking any existing clients.</summary>
    public async Task<(bool Ok, string? Token, string? Error)> RegenerateTokenAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_store.RegenerateAccessToken(out var newToken, out var err))
            {
                _lastError = err;
                StatusChanged?.Invoke();
                return (false, null, err);
            }

            if (_server.IsRunning)
            {
                _server.UpdateAccessToken(newToken);
            }

            _lastError = null;
            StatusChanged?.Invoke();
            return (true, newToken, null);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void NotifyEndpointsRefresh() => StatusChanged?.Invoke();

    private void OnServerStateChanged() => StatusChanged?.Invoke();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _server.StateChanged -= OnServerStateChanged;
        await _server.DisposeAsync().ConfigureAwait(false);
        _lifecycleGate.Dispose();
    }
}
