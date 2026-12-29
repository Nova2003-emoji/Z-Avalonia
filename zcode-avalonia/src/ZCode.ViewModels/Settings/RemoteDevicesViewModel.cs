using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Minimal SSH remote-device manager (M6.2). Hosts and cached remote projects come from
/// <c>remote.*</c>; hostd owns validation, persistence and the SSH tunnel lifecycle, so this VM
/// only edits the registry and asks to connect/disconnect.
/// </summary>
public sealed partial class RemoteDevicesViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteService? _remote;
    private readonly IUiDispatcher _dispatcher;
    private int _disposed;

    public RemoteDevicesViewModel(IRemoteService? remote = null, IUiDispatcher? dispatcher = null)
    {
        _remote = remote;
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        if (_remote is not null)
        {
            _remote.StatusChanged += OnStatusChanged;
            _remote.Closed += OnClosed;
        }
        StatusText = remote is null ? "本地服务未就绪（远端设备不可用）" : "远端设备未加载";
    }

    public ObservableCollection<RemoteHostRowViewModel> Hosts { get; } = [];

    public ObservableCollection<RemoteProjectRowViewModel> Projects { get; } = [];

    public bool IsAvailable => _remote is not null;

    /// <summary>
    /// Optional destructive-action confirmation taking <c>(title, message)</c>. The shell wires it
    /// to a modal window; tests and headless hosts leave it null so destructive calls stay direct.
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    [ObservableProperty]
    public partial RemoteHostRowViewModel? SelectedHost { get; set; }

    [ObservableProperty]
    public partial RemoteProjectRowViewModel? SelectedProject { get; set; }

    [ObservableProperty]
    public partial bool AutoReconnect { get; set; } = true;

    [ObservableProperty]
    public partial string HostId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Host { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Username { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PortText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SshConfigAlias { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PrivateKeyPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProjectId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProjectName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProjectRoot { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public string SelectedHostLabel => SelectedHost?.Label ?? "未选择主机";

    partial void OnSelectedHostChanged(RemoteHostRowViewModel? value)
    {
        OnPropertyChanged(nameof(SelectedHostLabel));
    }

    [RelayCommand]
    public Task LoadAsync(CancellationToken ct = default) => ReloadAsync(true, ct);

    private async Task ReloadAsync(bool updateStatus, CancellationToken ct = default)
    {
        if (_remote is null) return;
        IsBusy = true;
        Error = null;
        try
        {
            var result = await _remote.ListHostsAsync(ct);
            Apply(result);
            if (updateStatus)
            {
                StatusText = $"{Hosts.Count} 台远端设备 · {Projects.Count} 个远端项目";
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "远端设备加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void EditHost(RemoteHostRowViewModel? row)
    {
        row ??= SelectedHost;
        if (row is null) return;
        HostId = row.Id;
        DisplayName = row.Model.DisplayName ?? string.Empty;
        Host = row.Model.Target?.Host ?? string.Empty;
        Username = row.Model.Target?.Username ?? string.Empty;
        PortText = row.Model.Target?.Port is { } port
            ? port.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        SshConfigAlias = row.Model.Target?.SshConfigAlias ?? string.Empty;
        PrivateKeyPath = row.Model.Target?.PrivateKeyPath ?? string.Empty;
        StatusText = $"正在编辑 {row.Label}";
    }

    [RelayCommand]
    public void NewHost()
    {
        HostId = string.Empty;
        DisplayName = string.Empty;
        Host = string.Empty;
        Username = string.Empty;
        PortText = string.Empty;
        SshConfigAlias = string.Empty;
        PrivateKeyPath = string.Empty;
        StatusText = "新建远端主机";
    }

    [RelayCommand]
    public async Task SaveHostAsync(CancellationToken ct = default)
    {
        if (_remote is null) return;
        var host = Host.Trim();
        var alias = SshConfigAlias.Trim();
        if (host.Length == 0 && alias.Length == 0)
        {
            Error = "请填写主机地址或 SSH 配置别名";
            StatusText = Error;
            return;
        }
        int? port = null;
        if (!string.IsNullOrWhiteSpace(PortText))
        {
            if (!int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                || parsed is < 1 or > 65535)
            {
                Error = "端口必须是 1–65535";
                StatusText = Error;
                return;
            }
            port = parsed;
        }

        var id = HostId.Trim();
        if (id.Length == 0)
        {
            id = alias.Length > 0
                ? $"ssh:{alias}"
                : $"ssh:{Username.Trim()}@{host}:{port ?? 22}";
        }

        IsBusy = true;
        Error = null;
        try
        {
            await _remote.SaveHostAsync(new RemoteSaveHostParams
            {
                Id = id,
                DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim(),
                Target = new RemoteHostTargetDto
                {
                    Host = host.Length == 0 ? null : host,
                    Username = string.IsNullOrWhiteSpace(Username) ? null : Username.Trim(),
                    Port = port,
                    SshConfigAlias = alias.Length == 0 ? null : alias,
                    PrivateKeyPath = string.IsNullOrWhiteSpace(PrivateKeyPath)
                        ? null
                        : PrivateKeyPath.Trim(),
                },
            }, ct);
            await LoadAsync(ct);
            StatusText = $"已保存远端主机 {id}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "保存失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ConnectAsync(RemoteHostRowViewModel? row, CancellationToken ct = default)
    {
        if (_remote is null) return;
        row ??= SelectedHost;
        if (row is null) return;
        IsBusy = true;
        Error = null;
        try
        {
            var host = await _remote.ConnectAsync(row.Id, ct);
            await LoadAsync(ct);
            StatusText = $"已连接 {host.Label}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "连接失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DisconnectAsync(RemoteHostRowViewModel? row, CancellationToken ct = default)
    {
        if (_remote is null) return;
        row ??= SelectedHost;
        if (row is null) return;
        IsBusy = true;
        Error = null;
        try
        {
            var result = await _remote.DisconnectAsync(row.Id, ct);
            await LoadAsync(ct);
            StatusText = result.AlreadyDisconnected
                ? $"{row.Label} 已是离线状态"
                : $"已断开 {row.Label}（远端 core 保留）";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "断开失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RemoveHostAsync(RemoteHostRowViewModel? row, CancellationToken ct = default)
    {
        if (_remote is null) return;
        row ??= SelectedHost;
        if (row is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("移除远端设备", $"移除远端设备「{row.Label}」？缓存的远端项目与连接配置会被一并清除。")
                .ConfigureAwait(true))
        {
            StatusText = "已取消移除远端设备";
            return;
        }
        IsBusy = true;
        Error = null;
        try
        {
            await _remote.RemoveHostAsync(row.Id, ct);
            if (string.Equals(HostId, row.Id, StringComparison.Ordinal)) NewHost();
            await LoadAsync(ct);
            StatusText = $"已移除 {row.Label}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "移除失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task AddProjectAsync(CancellationToken ct = default)
    {
        if (_remote is null) return;
        var row = SelectedHost;
        if (row is null)
        {
            Error = "请先选择一台远端主机";
            StatusText = Error;
            return;
        }
        if (string.IsNullOrWhiteSpace(ProjectId))
        {
            Error = "请填写远端项目 ID";
            StatusText = Error;
            return;
        }
        IsBusy = true;
        Error = null;
        try
        {
            await _remote.AddProjectAsync(new RemoteAddProjectParams
            {
                HostId = row.Id,
                Project = new RemoteProjectDto
                {
                    ProjectId = ProjectId.Trim(),
                    Name = string.IsNullOrWhiteSpace(ProjectName) ? ProjectId.Trim() : ProjectName.Trim(),
                    Roots = string.IsNullOrWhiteSpace(ProjectRoot)
                        ? []
                        : [new RemoteRootDto { RootPath = ProjectRoot.Trim(), IsPrimary = true }],
                },
            }, ct);
            ProjectId = string.Empty;
            ProjectName = string.Empty;
            ProjectRoot = string.Empty;
            await LoadAsync(ct);
            StatusText = "已添加远端项目";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "添加项目失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RemoveProjectAsync(RemoteProjectRowViewModel? row, CancellationToken ct = default)
    {
        if (_remote is null || row is null) return;
        IsBusy = true;
        Error = null;
        try
        {
            await _remote.RemoveProjectAsync(row.Id, ct);
            if (string.Equals(SelectedProject?.Id, row.Id, StringComparison.Ordinal)) SelectedProject = null;
            await LoadAsync(ct);
            StatusText = $"已移除远端项目 {row.Label}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "移除项目失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public Task RemoveSelectedProjectAsync(CancellationToken ct = default) =>
        RemoveProjectAsync(SelectedProject, ct);

    [RelayCommand]
    public async Task ToggleAutoReconnectAsync(CancellationToken ct = default)
    {
        if (_remote is null) return;
        try
        {
            var result = await _remote.SetAutoReconnectAsync(AutoReconnect, ct);
            AutoReconnect = result.AutoReconnect;
            StatusText = AutoReconnect ? "已开启启动自动重连" : "已关闭启动自动重连";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            StatusText = "更新自动重连失败：" + ex.Message;
        }
    }

    private void Apply(RemoteListHostsResult result)
    {
        var selectedId = SelectedHost?.Id;
        Hosts.Clear();
        foreach (var host in result.Hosts) Hosts.Add(new RemoteHostRowViewModel(host));
        SelectedHost = Hosts.FirstOrDefault(row => row.Id == selectedId) ?? Hosts.FirstOrDefault();

        Projects.Clear();
        foreach (var project in result.Entries) Projects.Add(new RemoteProjectRowViewModel(project));
        AutoReconnect = result.AutoReconnect;
    }

    private void OnStatusChanged(RemoteStatusEvent status) => _dispatcher.Post(() =>
    {
        StatusText = $"远端 {status.SourceServerId ?? status.ProfileId ?? "session"} → {status.State}";
        _ = ReloadAsync(false);
    });

    private void OnClosed(RemoteClosedEvent closed) => _dispatcher.Post(() =>
    {
        StatusText = $"远端会话已关闭：{closed.RemoteSessionId}（{closed.Reason}）";
        _ = ReloadAsync(false);
    });

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_remote is not null)
        {
            _remote.StatusChanged -= OnStatusChanged;
            _remote.Closed -= OnClosed;
        }
    }
}

public sealed class RemoteHostRowViewModel
{
    public RemoteHostRowViewModel(RemoteHostDto model) => Model = model;

    public RemoteHostDto Model { get; }
    public string Id => Model.Id;
    public string Label => Model.Label;
    public string StatusText => Model.Online ? "在线" : "离线";
    public string TargetText
    {
        get
        {
            var target = Model.Target;
            if (target is null) return Id;
            var user = string.IsNullOrWhiteSpace(target.Username) ? string.Empty : target.Username + "@";
            var host = !string.IsNullOrWhiteSpace(target.SshConfigAlias)
                ? target.SshConfigAlias
                : target.Host ?? Id;
            var port = target.Port is { } value && value != 22 ? $":{value}" : string.Empty;
            return $"{user}{host}{port}";
        }
    }
}

public sealed class RemoteProjectRowViewModel
{
    public RemoteProjectRowViewModel(RemoteProjectEntryDto model) => Model = model;

    public RemoteProjectEntryDto Model { get; }
    public string Id => Model.Id;
    public string Label => string.IsNullOrWhiteSpace(Model.Name) ? Model.ProjectId : Model.Name;
    public string RootText => Model.Roots.Length == 0 ? "—" : Model.Roots[0].RootPath;
    public string HostId => Model.HostId;
}
