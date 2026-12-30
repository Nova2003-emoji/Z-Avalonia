using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Services;
using ZCode.Services.WebRemote;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Settings card ViewModel for Feature 3: Lightweight LAN / Tailscale Local Web Remote Control.
/// Strictly OFF by default. Never uses <c>ConfigureAwait(false)</c> before mutating UI state.
/// </summary>
public sealed partial class LocalWebRemoteViewModel : ObservableObject, IDisposable
{
    private readonly LocalWebRemoteService? _service;
    private readonly IUiDispatcher _dispatcher;
    private bool _syncingFromService;
    private int _disposed;
    private string? _rawToken;

    public LocalWebRemoteViewModel(
        LocalWebRemoteService? service = null,
        IUiDispatcher? dispatcher = null)
    {
        _service = service;
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;

        if (_service is not null)
        {
            _service.StatusChanged += OnServiceStatusChanged;
            ApplySnapshot(_service.GetSnapshot());
        }
        else
        {
            StatusMessage = "本地 Web 远程控制未初始化（默认关闭）";
        }
    }

    /// <summary>Raised when a copy button wants text placed on the desktop clipboard.</summary>
    public event Action<string>? ClipboardTextRequested;

    /// <summary>Optional confirmation dialog wired by MainWindow for token regeneration.</summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    public bool IsAvailable => _service is not null;

    public LocalizedOption[] BindModeOptions { get; } =
    [
        new(WebRemoteBindModes.Loopback, "仅本机 127.0.0.1"),
        new(WebRemoteBindModes.Tailscale, "仅 Tailscale"),
        new(WebRemoteBindModes.LanAll, "局域网与 Tailscale (0.0.0.0)"),
    ];

    public ObservableCollection<WebRemoteEndpointRowViewModel> Endpoints { get; } = [];

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    public partial string SelectedBindMode { get; set; } = WebRemoteBindModes.Loopback;

    [ObservableProperty]
    public partial string PortText { get; set; } = WebRemoteConfigState.DefaultPort.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBadgeText))]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial string ListeningEndpointText { get; set; } = "未监听";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectedClientsLabel))]
    public partial int ConnectedClientsCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    public partial string StatusMessage { get; set; } = "默认关闭，零端口监听、零云端中转。";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTokenText))]
    [NotifyPropertyChangedFor(nameof(ToggleTokenButtonLabel))]
    public partial bool IsTokenVisible { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTokenText))]
    public partial bool HasToken { get; set; }

    [ObservableProperty]
    public partial bool HasEndpoints { get; set; }

    public string StatusBadgeText => IsRunning ? "运行中" : "已停止";

    public string ConnectedClientsLabel => $"{ConnectedClientsCount} 个实时连接";

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    public string ToggleTokenButtonLabel => IsTokenVisible ? "隐藏令牌" : "显示令牌";

    public string DisplayTokenText =>
        !HasToken || string.IsNullOrEmpty(_rawToken)
            ? "首次启用时自动生成 256-bit 随机令牌"
            : IsTokenVisible
                ? _rawToken
                : "••••••••••••••••••••••••••••••••";

    partial void OnEnabledChanged(bool value)
    {
        if (_syncingFromService || _service is null) return;
        _ = ApplyAndRestartAsync();
    }

    [RelayCommand]
    public async Task ApplyAndRestartAsync(CancellationToken ct = default)
    {
        if (_service is null) return;
        if (!int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            !WebRemoteSettingsStore.IsValidPort(port))
        {
            ErrorMessage = $"端口必须是 {WebRemoteConfigState.MinPort}–{WebRemoteConfigState.MaxPort} 的整数";
            StatusMessage = ErrorMessage;
            if (Enabled)
            {
                _syncingFromService = true;
                try { Enabled = _service.GetSnapshot().IsRunning; }
                finally { _syncingFromService = false; }
            }
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var mode = WebRemoteBindModes.Parse(SelectedBindMode);
            var (ok, error) = await _service.ApplySettingsAsync(Enabled, mode, port, allowEphemeralPort: false, ct);
            ApplySnapshot(_service.GetSnapshot());
            if (!ok)
            {
                ErrorMessage = error ?? "应用设置失败";
                StatusMessage = ErrorMessage;
            }
            else
            {
                StatusMessage = IsRunning
                    ? $"已启动本地 Web 远程控制（{ListeningEndpointText}）"
                    : "已停止本地 Web 远程控制（端口已释放）";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusMessage = "操作失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void ToggleTokenVisibility()
    {
        IsTokenVisible = !IsTokenVisible;
    }

    [RelayCommand]
    public void CopyToken()
    {
        if (string.IsNullOrEmpty(_rawToken))
        {
            StatusMessage = "尚未生成访问令牌，启用后将自动生成";
            return;
        }
        ClipboardTextRequested?.Invoke(_rawToken);
        StatusMessage = "已复制访问令牌到剪贴板";
    }

    [RelayCommand]
    public async Task RegenerateTokenAsync(CancellationToken ct = default)
    {
        if (_service is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("重新生成访问令牌", "重新生成令牌后，所有已配对的手机/浏览器会话会立即失效并需要重新验证。确定继续吗？"))
        {
            StatusMessage = "已取消重新生成令牌";
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var (ok, _, error) = await _service.RegenerateTokenAsync(ct);
            ApplySnapshot(_service.GetSnapshot());
            if (!ok)
            {
                ErrorMessage = error ?? "重新生成令牌失败";
                StatusMessage = ErrorMessage;
            }
            else
            {
                StatusMessage = "已重新生成访问令牌，旧令牌与连接已失效";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusMessage = "重新生成令牌失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void CopyUrl(WebRemoteEndpointRowViewModel? row)
    {
        if (row is null || string.IsNullOrEmpty(row.Url)) return;
        ClipboardTextRequested?.Invoke(row.Url);
        StatusMessage = $"已复制访问地址：{row.Url}";
    }

    [RelayCommand]
    public void CopyPairingUrl(WebRemoteEndpointRowViewModel? row)
    {
        if (row is null || string.IsNullOrEmpty(row.PairingUrl)) return;
        ClipboardTextRequested?.Invoke(row.PairingUrl);
        StatusMessage = $"已复制配对链接（{row.Label}，含访问令牌，仅在受信任设备打开）";
    }

    [RelayCommand]
    public void RefreshEndpoints()
    {
        if (_service is null) return;
        _service.NotifyEndpointsRefresh();
        ApplySnapshot(_service.GetSnapshot());
        StatusMessage = Endpoints.Count > 0
            ? $"已检测 {Endpoints.Count} 个本机可用地址（零外网探测）"
            : "当前绑定模式下未检测到可用本机地址";
    }

    private void OnServiceStatusChanged() => _dispatcher.Post(() =>
    {
        if (Volatile.Read(ref _disposed) != 0 || _service is null) return;
        ApplySnapshot(_service.GetSnapshot());
    });

    private void ApplySnapshot(LocalWebRemoteStatusSnapshot snapshot)
    {
        _syncingFromService = true;
        try
        {
            Enabled = snapshot.Enabled;
            SelectedBindMode = WebRemoteBindModes.ToWireValue(snapshot.BindMode);
            PortText = snapshot.Port.ToString(CultureInfo.InvariantCulture);
            IsRunning = snapshot.IsRunning;
            ListeningEndpointText = snapshot.ListeningEndpoint ?? "未监听";
            ConnectedClientsCount = snapshot.ConnectedClients;
            _rawToken = snapshot.AccessToken;
            HasToken = !string.IsNullOrWhiteSpace(_rawToken);
            OnPropertyChanged(nameof(DisplayTokenText));
            if (!string.IsNullOrWhiteSpace(snapshot.LastError))
            {
                ErrorMessage = snapshot.LastError;
            }

            Endpoints.Clear();
            foreach (var ep in snapshot.Endpoints)
            {
                Endpoints.Add(new WebRemoteEndpointRowViewModel(ep));
            }
            HasEndpoints = Endpoints.Count > 0;
        }
        finally
        {
            _syncingFromService = false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_service is not null)
        {
            _service.StatusChanged -= OnServiceStatusChanged;
        }
    }
}

public sealed class WebRemoteEndpointRowViewModel(WebRemoteEndpointInfo info)
{
    public WebRemoteEndpointInfo Info { get; } = info;
    public string Label => Info.Label;
    public string Kind => Info.Kind;
    public string Url => Info.Url;
    public string PairingUrl => Info.PairingUrl;
    public string IpAddress => Info.IpAddress;
    public bool HasPairingToken => Info.PairingUrl.Contains("?token=", StringComparison.Ordinal);
}
