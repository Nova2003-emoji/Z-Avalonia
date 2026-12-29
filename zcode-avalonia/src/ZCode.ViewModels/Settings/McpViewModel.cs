using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Minimal MCP manager: list user/project servers, edit the raw server config object, toggle,
/// save (upsert) and delete. Everything goes through <see cref="IMcpService"/>, so hostd keeps
/// the read-merge-write and this view model never sees a config file path it could write.
/// </summary>
public sealed partial class McpViewModel : ObservableObject
{
    private readonly IMcpService? _mcp;
    private readonly Func<string?>? _workspace;

    public McpViewModel(IMcpService? mcp = null, Func<string?>? workspace = null)
    {
        _mcp = mcp;
        _workspace = workspace;
        StatusText = mcp is null ? "本地服务未就绪（MCP 管理不可用）" : "MCP 未加载";
    }

    public ObservableCollection<McpServerRowViewModel> Servers { get; } = [];

    /// <summary>
    /// Optional destructive-action confirmation taking <c>(title, message)</c>. The shell wires it
    /// to a modal window; tests and headless hosts leave it null so destructive calls stay direct.
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    public ObservableCollection<McpServerRowViewModel> FilteredServers { get; } = [];

    public bool IsAvailable => _mcp is not null;

    public int InstalledCount => Servers.Count;

    public int FilteredCount => FilteredServers.Count;

    public string ScopePillLabel => IsProjectScope ? "项目作用域" : "本机 · 用户";

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsEditorOpen { get; set; }

    partial void OnSearchQueryChanged(string value) => RebuildFilteredServers();

    partial void OnIsProjectScopeChanged(bool value) => OnPropertyChanged(nameof(ScopePillLabel));

    [RelayCommand]
    public void OpenNewServerEditor()
    {
        SelectedServer = null;
        Name = string.Empty;
        ConfigJson = "{\n  \"command\": \"npx\",\n  \"args\": []\n}";
        IsProjectScope = false;
        IsEditorOpen = true;
    }

    [RelayCommand]
    public void EditServer(McpServerRowViewModel? server)
    {
        if (server is null) return;
        SelectedServer = server;
        IsEditorOpen = true;
    }

    [RelayCommand]
    public void CancelEditor()
    {
        IsEditorOpen = false;
    }

    [RelayCommand]
    public async Task ToggleServerEnabledAsync(McpServerRowViewModel? server, CancellationToken ct = default)
    {
        await ToggleAsync(server, ct);
    }

    [ObservableProperty]
    public partial McpServerRowViewModel? SelectedServer { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConfigJson { get; set; } = "{\n \"command\": \"npx\",\n \"args\": []\n}";

    [ObservableProperty]
    public partial bool IsProjectScope { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (_mcp is null) return;
        IsBusy = true;
        try
        {
            var result = await _mcp.ListAsync(_workspace?.Invoke(), ct);
            Apply(result);
            StatusText = $"{Servers.Count} 个 MCP 服务";
        }
        catch (Exception ex)
        {
            StatusText = "MCP 加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SaveAsync(CancellationToken ct = default)
    {
        if (_mcp is null) return;
        if (string.IsNullOrWhiteSpace(Name))
        {
            StatusText = "请填写服务名称";
            return;
        }
        JsonElement config;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(ConfigJson) ? "{}" : ConfigJson);
            config = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            StatusText = "JSON 无效：" + ex.Message;
            return;
        }
        if (config.ValueKind != JsonValueKind.Object)
        {
            StatusText = "配置必须是 JSON 对象";
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _mcp.SaveAsync(Name.Trim(), config,
                IsProjectScope ? _workspace?.Invoke() : null, _workspace?.Invoke(), ct);
            Apply(result);
            SelectedServer = Servers.FirstOrDefault(server =>
                string.Equals(server.Name, Name.Trim(), StringComparison.Ordinal));
            StatusText = "已保存 " + Name.Trim();
            IsEditorOpen = false;
        }
        catch (Exception ex)
        {
            StatusText = "MCP 保存失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task DeleteAsync(McpServerRowViewModel? server, CancellationToken ct = default)
    {
        if (_mcp is null) return;
        server ??= SelectedServer;
        if (server is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("删除 MCP 服务", $"删除 MCP 服务「{server.Name}」？此操作无法撤销。").ConfigureAwait(true))
        {
            StatusText = "已取消删除 MCP 服务";
            return;
        }
        IsBusy = true;
        try
        {
            var result = await _mcp.DeleteAsync(server.Name, server.Scope == "project" ? server.ProjectPath : null,
                server.Source, _workspace?.Invoke(), ct);
            Apply(result);
            if (string.Equals(SelectedServer?.Name, server.Name, StringComparison.Ordinal))
            {
                SelectedServer = null;
            }
            StatusText = "已删除 " + server.Name;
        }
        catch (Exception ex)
        {
            StatusText = "MCP 删除失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ToggleAsync(McpServerRowViewModel? server, CancellationToken ct = default)
    {
        if (_mcp is null) return;
        server ??= SelectedServer;
        if (server is null) return;
        IsBusy = true;
        try
        {
            var result = await _mcp.SetEnabledAsync(server.Name, !server.Enabled,
                server.Scope == "project" ? server.ProjectPath : null, server.Source,
                _workspace?.Invoke(), ct);
            Apply(result);
            StatusText = $"{server.Name} → {(!server.Enabled ? "已启用" : "已停用")}";
        }
        catch (Exception ex)
        {
            StatusText = "MCP 切换失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Apply(McpListResult result)
    {
        Servers.Clear();
        foreach (var server in result.Servers) Servers.Add(new McpServerRowViewModel(server));
        OnPropertyChanged(nameof(InstalledCount));
        RebuildFilteredServers();
    }

    private void RebuildFilteredServers()
    {
        var query = SearchQuery?.Trim() ?? string.Empty;
        FilteredServers.Clear();
        foreach (var server in Servers)
        {
            if (string.IsNullOrEmpty(query)
                || server.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || server.TransportSummary.Contains(query, StringComparison.OrdinalIgnoreCase)
                || server.ScopeLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredServers.Add(server);
            }
        }
        OnPropertyChanged(nameof(FilteredCount));
    }

    partial void OnSelectedServerChanged(McpServerRowViewModel? value)
    {
        if (value is null) return;
        Name = value.Name;
        IsProjectScope = value.Scope == "project";
        ConfigJson = value.Config.ValueKind == JsonValueKind.Undefined
            ? "{}"
            : ZCodeJson.Serialize(value.Config);
    }
}

/// <summary>One MCP server row (bindable toggle/delete buttons).</summary>
public sealed partial class McpServerRowViewModel : ObservableObject
{
    public McpServerRowViewModel(McpServerDto server)
    {
        Name = server.Name;
        Enabled = server.Enabled;
        Scope = server.Scope;
        Source = server.Source;
        Config = server.Config;
        ProjectPath = server.ProjectPath;
        FilePath = server.FilePath;
        ReadOnly = server.ReadOnly;
    }

    public string Name { get; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    public string Scope { get; }

    public string Source { get; }

    public JsonElement Config { get; }

    public string? ProjectPath { get; }

    public string FilePath { get; }

    public bool ReadOnly { get; }

    public string ScopeLabel => Scope == "project" ? "项目" : "用户";

    public string StateLabel => Enabled ? "已启用" : "已停用";

    public string ConfigPreview => Config.ValueKind == JsonValueKind.Object
        ? string.Join(", ", Config.EnumerateObject().Select(property => property.Name))
        : "—";

    public bool IsStatusReady => Enabled;

    public string TransportSummary
    {
        get
        {
            if (Config.ValueKind != JsonValueKind.Object) return ScopeLabel;
            if (Config.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
            {
                var url = urlProp.GetString() ?? string.Empty;
                var type = Config.TryGetProperty("type", out var tProp) && tProp.ValueKind == JsonValueKind.String
                    ? tProp.GetString() ?? "http"
                    : "http";
                return $"{type} · {url}";
            }
            if (Config.TryGetProperty("command", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
            {
                var cmd = cmdProp.GetString() ?? string.Empty;
                var args = new List<string>();
                if (Config.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in argsProp.EnumerateArray())
                    {
                        if (a.ValueKind == JsonValueKind.String)
                        {
                            var s = a.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) args.Add(s);
                        }
                    }
                }
                return args.Count > 0 ? $"stdio · {cmd} {string.Join(' ', args)}" : $"stdio · {cmd}";
            }
            return $"{ScopeLabel} · {ConfigPreview}";
        }
    }

    partial void OnEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(IsStatusReady));
    }
}
