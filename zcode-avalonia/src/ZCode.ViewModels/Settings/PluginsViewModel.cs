using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.ViewModels.Shell;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// L1 plugin management (M6.3): list installed plugins, toggle/update/uninstall, install from a
/// marketplace, and manage marketplaces + workspace trust. Everything routes through
/// <see cref="IPluginsService"/>; the agent owns the plugin roots, the marketplace cache and the
/// trust store.
/// <para>
/// Plugin *UI pages* (extension panels rendered inside the conversation) are not supported: they
/// need a Chromium sandbox. <see cref="CapabilityText"/> prints the agent's own
/// <c>capability.supported/reason</c> so the limitation is visible instead of hidden.
/// </para>
/// </summary>
public sealed partial class PluginsViewModel : ObservableObject, IDisposable
{
    private readonly IPluginsService? _plugins;
    private readonly Func<string?>? _workspace;
    private readonly ClientPluginRegistry? _clientPlugins;
    private readonly AutonomousPermissionGate? _decisionGate;
    private readonly IUiDispatcher _dispatcher;
    private readonly IOfficialMarketplaceCatalogClient? _officialCatalogClient;
    private readonly Func<DateTimeOffset> _utcNow;
    private int _disposed;

    public PluginsViewModel(
        IPluginsService? plugins = null,
        Func<string?>? workspace = null,
        ClientPluginRegistry? clientPlugins = null,
        AutonomousPermissionGate? decisionGate = null,
        IUiDispatcher? dispatcher = null,
        IOfficialMarketplaceCatalogClient? officialCatalogClient = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _plugins = plugins;
        _workspace = workspace;
        _clientPlugins = clientPlugins;
        _decisionGate = decisionGate;
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _officialCatalogClient = officialCatalogClient;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        StatusText = plugins is null ? "本地服务未就绪（插件管理不可用）" : "插件未加载";
        CapabilityText = "插件能力未读取";
        _zAvaloniaSourceRemovedByUser = _clientPlugins?.IsMarketplaceOptedOut(OfficialMarketplaceConstants.ZAvaloniaPluginsId) ?? false;
        InitializeClientPlugins();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancelPendingDescribe();
        if (_decisionGate is not null)
        {
            _decisionGate.AuditRecorded -= OnDecisionAuditRecorded;
        }
    }

    public ObservableCollection<PluginRowViewModel> Plugins { get; } = [];

    public ObservableCollection<PluginRowViewModel> InstalledUserPlugins { get; } = [];

    public ObservableCollection<PluginRowViewModel> BuiltInPlugins { get; } = [];

    public ObservableCollection<MarketplaceRowViewModel> Marketplaces { get; } = [];

    public ObservableCollection<PluginStoreRowViewModel> Available { get; } = [];

    public bool IsAvailable => _plugins is not null;

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActiveSubTab { get; set; } = "plugins";

    [ObservableProperty]
    public partial bool IsMarketplaceOpen { get; set; }

    [ObservableProperty]
    public partial bool IsAddSourceOpen { get; set; }

    public bool IsPluginsSubTab => ActiveSubTab == "plugins";

    public bool IsMcpSubTab => ActiveSubTab == "mcp";

    public bool IsSkillsSubTab => ActiveSubTab == "skills";

    public bool IsInstalledListVisible => IsPluginsSubTab && !IsMarketplaceOpen;

    public bool IsMarketplaceViewVisible => IsPluginsSubTab && IsMarketplaceOpen;

    public int InstalledUserCount => InstalledUserPlugins.Count;

    public int BuiltInCount => BuiltInPlugins.Count;

    public int TotalPluginCount => Plugins.Count;

    partial void OnSearchQueryChanged(string value) => RebuildPluginGroups();

    partial void OnActiveSubTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsPluginsSubTab));
        OnPropertyChanged(nameof(IsMcpSubTab));
        OnPropertyChanged(nameof(IsSkillsSubTab));
        OnPropertyChanged(nameof(IsInstalledListVisible));
        OnPropertyChanged(nameof(IsMarketplaceViewVisible));
    }

    partial void OnIsMarketplaceOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsInstalledListVisible));
        OnPropertyChanged(nameof(IsMarketplaceViewVisible));
        if (value)
        {
            _ = SyncOfficialMarketplaceAsync(force: false);
        }
    }

    [RelayCommand]
    public void SelectSubTab(string? tab)
    {
        ActiveSubTab = string.IsNullOrWhiteSpace(tab) ? "plugins" : tab;
        if (ActiveSubTab != "plugins") IsMarketplaceOpen = false;
    }

    [RelayCommand]
    public void ToggleMarketplace() => IsMarketplaceOpen = !IsMarketplaceOpen;

    [RelayCommand]
    public void OpenMarketplace() => IsMarketplaceOpen = true;

    [RelayCommand]
    public void CloseMarketplace() => IsMarketplaceOpen = false;

    [RelayCommand]
    public void ToggleAddSource() => IsAddSourceOpen = !IsAddSourceOpen;

    [RelayCommand]
    public async Task ToggleEnabledAsync(PluginRowViewModel? plugin, CancellationToken ct = default)
    {
        if (plugin is null) return;
        if (plugin.IsClientPlugin && _clientPlugins is not null)
        {
            var next = !plugin.Enabled;
            _clientPlugins.SetEnabled(plugin.Id, next);
            RebuildAllPluginLists();
            StatusText = $"{plugin.Name} → {(next ? "已启用" : "已停用")}";
            return;
        }
        if (_plugins is null) return;
        await RunAsync(async () =>
        {
            var result = await _plugins.SetEnabledAsync(plugin.Id, !plugin.Enabled, _workspace?.Invoke(), ct);
            StatusText = $"{plugin.Name} → {(result.Enabled ? "已启用" : "已停用")}";
        }, ct);
        await LoadAsync(ct);
    }

    [RelayCommand]
    public async Task UpdatePluginAsync(PluginRowViewModel? plugin, CancellationToken ct = default)
    {
        if (_plugins is null || plugin is null || plugin.IsClientPlugin) return;
        SelectedPlugin = plugin;
        await UpdateAsync(ct);
    }

    [RelayCommand]
    public async Task UninstallPluginAsync(PluginRowViewModel? plugin, CancellationToken ct = default)
    {
        if (plugin is null) return;
        if (plugin.IsClientPlugin && _clientPlugins is not null)
        {
            // Native client plugins uninstall too (e.g. the autonomous gate changes approval UX);
            // they deserve the same confirmation as CLI plugins.
            if (ConfirmAsync is { } confirmClient &&
                !await confirmClient("卸载插件", $"卸载插件「{plugin.Name}」？相关配置会保留，可随时重新安装。")
                    .ConfigureAwait(true))
            {
                StatusText = "已取消卸载插件";
                return;
            }

            _clientPlugins.Uninstall(plugin.Id);
            if (string.Equals(plugin.Id, ClientPluginIds.AutonomousDecision, StringComparison.Ordinal))
            {
                IsDecisionConfigOpen = false;
            }
            else if (string.Equals(plugin.Id, ClientPluginIds.WebPreviewStudio, StringComparison.Ordinal))
            {
                IsWebPreviewConfigOpen = false;
            }
            RebuildAllPluginLists();
            StatusText = $"已卸载 {plugin.Name}（已恢复原版逻辑，可在插件市场重新安装）";
            return;
        }
        if (_plugins is null) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("卸载插件", $"卸载插件「{plugin.Name}」？相关配置会保留，可随时重新安装。")
                .ConfigureAwait(true))
        {
            StatusText = "已取消卸载插件";
            return;
        }
        SelectedPlugin = plugin;
        await UninstallAsync(ct);
    }

    [RelayCommand]
    public async Task InstallEntryAsync(PluginStoreRowViewModel? entry, CancellationToken ct = default)
    {
        if (entry is null) return;
        if (entry.IsRestorableBuiltin)
        {
            await RestoreBuiltinEntryAsync(entry, ct).ConfigureAwait(true);
            return;
        }
        if (entry.IsClientPlugin && _clientPlugins is not null && !string.IsNullOrWhiteSpace(entry.ClientPluginId))
        {
            _clientPlugins.Install(entry.ClientPluginId);
            RebuildAllPluginLists();
            StatusText = $"已安装并启用 {entry.Label}";
            if (string.Equals(entry.ClientPluginId, ClientPluginIds.AutonomousDecision, StringComparison.Ordinal))
            {
                IsMarketplaceOpen = false;
                LoadDecisionConfigFields();
                RefreshDecisionAudits();
                IsDecisionConfigOpen = true;
            }
            else if (string.Equals(entry.ClientPluginId, ClientPluginIds.WebPreviewStudio, StringComparison.Ordinal))
            {
                IsMarketplaceOpen = false;
                LoadWebPreviewConfigFields();
                IsWebPreviewConfigOpen = true;
            }
            return;
        }
        if (_plugins is null) return;
        SelectedAvailable = entry;
        InstallPluginName = entry.Name;
        InstallMarketplace = entry.Marketplace;
        await InstallAsync(ct).ConfigureAwait(true);
    }

    private void RebuildPluginGroups()
    {
        var query = SearchQuery?.Trim() ?? string.Empty;
        InstalledUserPlugins.Clear();
        BuiltInPlugins.Clear();
        foreach (var plugin in Plugins)
        {
            if (!string.IsNullOrEmpty(query)
                && !plugin.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !plugin.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !plugin.Marketplace.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (plugin.IsBuiltIn) BuiltInPlugins.Add(plugin);
            else InstalledUserPlugins.Add(plugin);
        }
        OnPropertyChanged(nameof(InstalledUserCount));
        OnPropertyChanged(nameof(BuiltInCount));
        OnPropertyChanged(nameof(TotalPluginCount));
    }

    [ObservableProperty]
    public partial PluginRowViewModel? SelectedPlugin { get; set; }

    [ObservableProperty]
    public partial PluginStoreRowViewModel? SelectedAvailable { get; set; }

    [ObservableProperty]
    public partial MarketplaceRowViewModel? SelectedMarketplace { get; set; }

    [ObservableProperty]
    public partial string MarketplaceSource { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string InstallMarketplace { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string InstallPluginName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConfigJson { get; set; } = "{\n \n}";

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CapabilityText { get; set; } = "插件能力未读取";

    [ObservableProperty]
    public partial string DetailsText { get; set; } = "选择插件查看详情";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public string CountLabel => $"{Plugins.Count} 个已安装 · {Available.Count} 个可安装";

    /// <summary>
    /// Optional destructive-action confirmation taking <c>(title, message)</c>. The shell wires it
    /// to a modal window; tests and headless hosts leave it null so destructive calls stay direct.
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    [RelayCommand]
    public async Task LoadAsync(CancellationToken ct = default)
    {
        RefreshDecisionAudits();
        if (_plugins is null)
        {
            await SyncOfficialCdnCatalogCoreAsync(force: false, ct).ConfigureAwait(true);
            RebuildAllPluginLists();
            return;
        }
        IsBusy = true;
        try
        {
            var diagnosticsCount = await LoadFromAgentCoreAsync(ct).ConfigureAwait(true);
            RebuildAllPluginLists();

            var syncedAgentOfficial = await SyncOfficialMarketplaceCoreAsync(force: false, ct)
                .ConfigureAwait(true);
            if (syncedAgentOfficial)
            {
                diagnosticsCount = await LoadFromAgentCoreAsync(ct).ConfigureAwait(true);
            }

            RebuildAllPluginLists();

            StatusText = $"{CountLabel} · {Marketplaces.Count} 个市场";
            if (diagnosticsCount > 0)
            {
                StatusText += $" · {diagnosticsCount} 条诊断";
            }
        }
        catch (Exception ex)
        {
            RebuildAllPluginLists();
            StatusText = "插件加载失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<int> LoadFromAgentCoreAsync(CancellationToken ct)
    {
        if (_plugins is null) return 0;

        var list = await _plugins.ListAsync(_workspace?.Invoke(), ct).ConfigureAwait(true);
        _cliPlugins.Clear();
        foreach (var plugin in list.Plugins) _cliPlugins.Add(new PluginRowViewModel(plugin));

        var overview = await _plugins.GetOverviewAsync(_workspace?.Invoke(), ct)
            .ConfigureAwait(true);
        Marketplaces.Clear();
        foreach (var marketplace in overview.Marketplaces)
        {
            Marketplaces.Add(new MarketplaceRowViewModel(marketplace));
        }

        _cliAvailable.Clear();
        foreach (var entry in overview.AvailablePlugins)
        {
            _cliAvailable.Add(new PluginStoreRowViewModel(entry));
        }

        _cliRestorableBuiltins.Clear();
        foreach (var builtin in overview.RestorableBuiltins)
        {
            _cliRestorableBuiltins.Add(PluginStoreRowViewModel.FromRestorableBuiltin(builtin));
        }

        CapabilityText = overview.Capability.Supported
            ? "市场能力：可用（支持 Z-Avalonia 原生扩展与 Skills / MCP / Hooks / Agent；第三方插件 UI 页面（Webview）不加载）"
            : $"市场能力：CLI 市场不可用（{overview.Capability.Reason ?? "unknown"}）；原生客户端插件可用，第三方插件 UI 页面不提供";

        return CountUserFacingDiagnostics(list.Diagnostics) + CountUserFacingDiagnostics(overview.Diagnostics);
    }

    [RelayCommand]
    public async Task InstallAsync(CancellationToken ct = default)
    {
        if (_plugins is null) return;
        var name = !string.IsNullOrWhiteSpace(InstallPluginName)
            ? InstallPluginName.Trim()
            : SelectedAvailable?.Name;
        var marketplace = !string.IsNullOrWhiteSpace(InstallMarketplace)
            ? InstallMarketplace.Trim()
            : SelectedAvailable?.Marketplace ?? SelectedMarketplace?.Id;
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(marketplace))
        {
            StatusText = "安装需要插件名与市场（选择市场条目或手动填写）";
            return;
        }

        await RunAsync(async () =>
        {
            // If the user installs a plugin from our default Z-Avalonia-Plugins catalog while the
            // agent hasn't registered the GitHub source yet (e.g. startup was offline), register it first.
            if (string.Equals(marketplace, OfficialMarketplaceConstants.ZAvaloniaPluginsId, StringComparison.OrdinalIgnoreCase)
                && !Marketplaces.Any(m => string.Equals(m.Id, OfficialMarketplaceConstants.ZAvaloniaPluginsId, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    await _plugins.AddMarketplaceAsync(
                        OfficialMarketplaceConstants.ZAvaloniaPluginsRepoSource,
                        _workspace?.Invoke(),
                        ct).ConfigureAwait(true);
                    _zAvaloniaSourceRemovedByUser = false;
                    _clientPlugins?.SetMarketplaceOptedOut(OfficialMarketplaceConstants.ZAvaloniaPluginsId, false);
                }
                catch
                {
                    // Fall through to InstallAsync so the agent returns any concrete diagnostic.
                }
            }

            var result = await _plugins.InstallAsync(name, marketplace, workspacePath: _workspace?.Invoke(), ct: ct)
                .ConfigureAwait(true);
            StatusText = result.Diagnostics.Length > 0 && result.InstalledPlugins.Length == 0
                ? $"安装未完成：{result.Diagnostics[0].Message}"
                : $"已安装 {name}（依赖 {result.DependencyClosure.Length} 个）";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task UninstallAsync(CancellationToken ct = default)
    {
        if (_plugins is null || SelectedPlugin is not { } plugin) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("卸载插件", $"卸载插件「{plugin.Name}」？相关配置会保留，可随时重新安装。")
                .ConfigureAwait(true))
        {
            StatusText = "已取消卸载插件";
            return;
        }
        await RunAsync(async () =>
        {
            var result = await _plugins.UninstallAsync(plugin.Id, workspacePath: _workspace?.Invoke(), ct: ct)
                .ConfigureAwait(true);
            StatusText = result.Diagnostics.Length > 0
                ? $"卸载 {plugin.Name} 返回诊断：{result.Diagnostics[0].Message}"
                : $"已卸载 {plugin.Name}";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task ToggleAsync(CancellationToken ct = default)
    {
        if (_plugins is null || SelectedPlugin is not { } plugin) return;
        await RunAsync(async () =>
        {
            var result = await _plugins.SetEnabledAsync(plugin.Id, !plugin.Enabled, _workspace?.Invoke(), ct)
                .ConfigureAwait(true);
            StatusText = $"{plugin.Name} → {(result.Enabled ? "已启用" : "已停用")}";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task UpdateAsync(CancellationToken ct = default)
    {
        if (_plugins is null || SelectedPlugin is not { } plugin) return;
        await RunAsync(async () =>
        {
            var result = await _plugins.UpdateAsync(plugin.Id, plugin.Marketplace, _workspace?.Invoke(), ct)
                .ConfigureAwait(true);
            StatusText = $"已请求更新 {plugin.Name}（{Shorten(result)}）";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task ConfigureAsync(CancellationToken ct = default)
    {
        if (_plugins is null || SelectedPlugin is not { } plugin) return;
        JsonElement options;
        try
        {
            using var document = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(ConfigJson) ? "{}" : ConfigJson);
            options = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            StatusText = "配置 JSON 无效：" + ex.Message;
            return;
        }
        if (options.ValueKind != JsonValueKind.Object)
        {
            StatusText = "插件配置必须是 JSON 对象";
            return;
        }

        await RunAsync(async () =>
        {
            var result = await _plugins.ConfigureAsync(plugin.Id, options, workspacePath: _workspace?.Invoke(), ct: ct)
                .ConfigureAwait(true);
            StatusText = result.Diagnostics.Length > 0
                ? $"配置 {plugin.Name}：{result.Diagnostics[0].Message}"
                : $"已保存 {plugin.Name} 的配置";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task ResetConfigAsync(CancellationToken ct = default)
    {
        if (_plugins is null || SelectedPlugin is not { } plugin) return;
        await RunAsync(async () =>
        {
            await _plugins.ResetConfigAsync(plugin.Id, workspacePath: _workspace?.Invoke(), ct: ct)
                .ConfigureAwait(true);
            StatusText = $"已重置 {plugin.Name} 的配置";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task ValidateAsync(CancellationToken ct = default)
    {
        if (_plugins is null) return;
        var name = SelectedPlugin?.Name ?? SelectedAvailable?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            StatusText = "请选择一个插件再校验";
            return;
        }
        await RunAsync(async () =>
        {
            var result = await _plugins.ValidateAsync(name,
                SelectedPlugin?.Marketplace ?? SelectedAvailable?.Marketplace,
                workspacePath: _workspace?.Invoke(), ct: ct).ConfigureAwait(true);
            StatusText = result.Ok
                ? $"{name} 校验通过"
                : $"{name} 校验失败：{result.Diagnostics.FirstOrDefault()?.Message ?? "unknown"}";
        }, ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task RestoreBuiltinAsync(CancellationToken ct = default)
    {
        if (_plugins is null || SelectedPlugin is not { } plugin) return;
        await RunAsync(async () =>
        {
            await _plugins.RestoreBuiltinAsync(plugin.Id, _workspace?.Invoke(), ct)
                .ConfigureAwait(true);
            StatusText = $"已恢复内置 {plugin.Name}";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task TrustAsync(CancellationToken ct = default)
    {
        if (_plugins is null || SelectedPlugin is not { } plugin) return;
        if (plugin.Trust is not { } trust)
        {
            StatusText = $"{plugin.Name} 没有待授权的插件根（不需要信任）";
            return;
        }
        await RunAsync(async () =>
        {
            await _plugins.SetWorkspaceTrustAsync(trust.PluginRoot, trust.DeclarationDigest, true,
                _workspace?.Invoke(), ct).ConfigureAwait(true);
            StatusText = $"已信任 {plugin.Name}（{trust.PluginRoot}）";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task RevokeTrustAsync(CancellationToken ct = default)
    {
        if (_plugins is null || SelectedPlugin is not { } plugin) return;
        if (plugin.Trust is not { } trust)
        {
            StatusText = $"{plugin.Name} 没有插件根信任记录";
            return;
        }
        await RunAsync(async () =>
        {
            await _plugins.SetWorkspaceTrustAsync(trust.PluginRoot, trust.DeclarationDigest, false,
                _workspace?.Invoke(), ct).ConfigureAwait(true);
            StatusText = $"已撤销 {plugin.Name} 的信任";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task AddMarketplaceAsync(CancellationToken ct = default)
    {
        if (_plugins is null) return;
        if (string.IsNullOrWhiteSpace(MarketplaceSource))
        {
            StatusText = "请填写市场来源（URL 或本地路径）";
            return;
        }
        await RunAsync(async () =>
        {
            var source = MarketplaceSource.Trim();
            var result = await _plugins.AddMarketplaceAsync(source,
                _workspace?.Invoke(), ct).ConfigureAwait(true);
            if (source.Contains("Z-Avalonia-Plugins", StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, OfficialMarketplaceConstants.ZAvaloniaPluginsId, StringComparison.OrdinalIgnoreCase))
            {
                _zAvaloniaSourceRemovedByUser = false;
                _clientPlugins?.SetMarketplaceOptedOut(OfficialMarketplaceConstants.ZAvaloniaPluginsId, false);
            }
            StatusText = result.Diagnostics.Length > 0
                ? $"添加市场返回诊断：{result.Diagnostics[0].Message}"
                : $"已添加市场 {source}";
            MarketplaceSource = string.Empty;
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task RemoveMarketplaceAsync(CancellationToken ct = default)
    {
        if (_plugins is null || SelectedMarketplace is not { } marketplace) return;
        if (ConfirmAsync is { } confirm &&
            !await confirm("移除插件市场", $"移除插件市场「{marketplace.Id}」？已安装的插件不受影响。")
                .ConfigureAwait(true))
        {
            StatusText = "已取消移除插件市场";
            return;
        }
        await RunAsync(async () =>
        {
            var result = await _plugins.RemoveMarketplaceAsync(marketplace.Id, _workspace?.Invoke(), ct)
                .ConfigureAwait(true);
            if (result.Diagnostics.Length == 0 &&
                string.Equals(marketplace.Id, OfficialMarketplaceConstants.ZAvaloniaPluginsId, StringComparison.OrdinalIgnoreCase))
            {
                _zAvaloniaSourceRemovedByUser = true;
                _clientPlugins?.SetMarketplaceOptedOut(OfficialMarketplaceConstants.ZAvaloniaPluginsId, true);
                _zAvaloniaCommunityEntries.Clear();
            }
            StatusText = result.Diagnostics.Length > 0
                ? $"移除市场返回诊断：{result.Diagnostics[0].Message}"
                : $"已移除市场 {marketplace.Id}";
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public async Task UpdateMarketplaceAsync(CancellationToken ct = default)
    {
        if (_plugins is null)
        {
            await SyncOfficialMarketplaceAsync(force: true, ct).ConfigureAwait(true);
            return;
        }
        var targetId = SelectedMarketplace?.Id;
        await RunAsync(async () =>
        {
            try
            {
                var result = await _plugins.UpdateMarketplaceAsync(targetId,
                    _workspace?.Invoke(), ct).ConfigureAwait(true);
                var visibleDiagnostics = FilterUserFacingDiagnostics(result.Diagnostics);
                StatusText = visibleDiagnostics.Count > 0
                    ? $"刷新市场返回诊断：{visibleDiagnostics[0].Message}"
                    : "已刷新市场";
            }
            catch (Exception ex) when (IsToleratedClaudeMarketplaceFailure(targetId, ex.Message))
            {
                // Silently tolerate GitHub (claude-plugins-official) failures when offline or rate-limited.
                StatusText = "已刷新可用市场（Claude 官方 GitHub 源当前不可达，已静默跳过）";
            }
        }, ct).ConfigureAwait(true);
        await SyncOfficialCdnCatalogGuardedAsync(force: true, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
    }

    partial void OnSelectedPluginChanged(PluginRowViewModel? value)
    {
        if (value is null)
        {
            DetailsText = "选择插件查看详情";
            return;
        }

        var parts = new List<string>
        {
            $"{value.Name} {value.Version}",
            $"市场：{value.Marketplace} · 来源：{value.Source}",
            value.Description,
            $"技能根 {value.SkillRootCount} · 命令根 {value.CommandRootCount} · MCP {value.McpServerNames.Length}",
            value.Trust is { } trust
                ? $"插件根：{trust.PluginRoot} · 信任：{trust.State}"
                : "插件根：—",
            value.RootPath,
        };
        DetailsText = string.Join('\n', parts.Where(part => !string.IsNullOrWhiteSpace(part)));
    }

    partial void OnSelectedAvailableChanged(PluginStoreRowViewModel? value)
    {
        if (value is null) return;
        InstallPluginName = value.Name;
        InstallMarketplace = value.Marketplace;
    }

    private async Task RunAsync(Func<Task> action, CancellationToken ct)
    {
        _ = ct;
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText = "插件操作失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string Shorten(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return "ok";
        var text = ZCodeJson.Serialize(value);
        return text.Length > 80 ? text[..80] + "…" : text;
    }
}

/// <summary>One installed plugin row.</summary>
public sealed partial class PluginRowViewModel : ObservableObject
{
    public PluginRowViewModel(PluginInfoDto plugin)
    {
        Id = plugin.Id;
        Name = plugin.Name;
        Description = PluginDisplayCatalog.ResolveDescription(plugin.Id, plugin.Name, plugin.Description);
        Version = string.IsNullOrWhiteSpace(plugin.Version) ? "—" : plugin.Version!;
        Enabled = plugin.Enabled;
        Source = plugin.Source;
        Marketplace = plugin.Marketplace;
        Author = plugin.Author ?? string.Empty;
        AuthorUrl = plugin.AuthorUrl ?? string.Empty;
        Homepage = plugin.Homepage ?? string.Empty;
        SkillRootCount = plugin.SkillRootCount;
        CommandRootCount = plugin.CommandRootCount;
        McpServerNames = plugin.McpServerNames;
        RootPath = plugin.RootPath;
        Trust = plugin.WorkspaceTrust;
        RawComponents = plugin.Components;
        HasUnsupportedWebviewUi = PluginCompatibilityHelper.HasUnsupportedWebviewUi(plugin);
        IconKey = PluginDisplayCatalog.ResolveIconKey(plugin.Id, plugin.Name, category: null, isClientPlugin: false);
    }

    private PluginRowViewModel(ClientPluginDescriptor descriptor, bool enabled)
    {
        Id = descriptor.Id;
        Name = descriptor.Name;
        Description = descriptor.Description;
        Version = $"v{descriptor.Version}";
        Enabled = enabled;
        Source = "client";
        Marketplace = OfficialMarketplaceConstants.NativeClientMarketplaceId;
        Author = "ZCode Avalonia";
        AuthorUrl = string.Empty;
        Homepage = string.Empty;
        McpServerNames = [];
        RootPath = string.Empty;
        RawComponents = [];
        IsClientPlugin = true;
        HasConfiguration = descriptor.HasConfiguration;
        HasUnsupportedWebviewUi = false;
        IconKey = PluginDisplayCatalog.ResolveIconKey(descriptor.Id, descriptor.Name, descriptor.Category, isClientPlugin: true);
    }

    public static PluginRowViewModel FromClientPlugin(ClientPluginDescriptor descriptor, bool enabled) =>
        new(descriptor, enabled);

    public string IconKey { get; }

    public bool IsClientPlugin { get; }

    public bool HasConfiguration { get; }

    public bool SupportsUpdate => !IsClientPlugin;

    public bool HasUnsupportedWebviewUi { get; }

    public string BadgeLabel => IsClientPlugin ? "原生扩展" : string.Empty;

    public bool HasBadge => IsClientPlugin;

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    public string Version { get; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    public string Source { get; }

    public string Marketplace { get; }

    public string Author { get; }

    public string AuthorUrl { get; }

    public string Homepage { get; }

    public int SkillRootCount { get; }

    public int CommandRootCount { get; }

    public string[] McpServerNames { get; }

    public string RootPath { get; }

    public PluginWorkspaceTrustDto? Trust { get; }

    public JsonElement[] RawComponents { get; }

    public string StateLabel => Enabled ? "已启用" : "已停用";

    public string TrustLabel => Trust is null
        ? "无需信任"
        : Trust.Trusted ? "已信任" : "待信任";

    public string DisplayName => IsClientPlugin
        ? Name
        : PluginDisplayCatalog.ResolveDisplayName(Id, Name, Name);

    public bool IsBuiltIn =>
        string.Equals(Source, "builtin", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Marketplace, "builtin", StringComparison.OrdinalIgnoreCase);

    public bool IsStatusReady => Enabled;

    public string Subtitle => $"{Version} · {Marketplace} · {TrustLabel}";

    partial void OnEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(IsStatusReady));
    }
}

/// <summary>One marketplace row.</summary>
public sealed partial class MarketplaceRowViewModel : ObservableObject
{
    public MarketplaceRowViewModel(PluginMarketplaceDto marketplace)
    {
        Id = marketplace.Id;
        Name = string.IsNullOrWhiteSpace(marketplace.Name) ? marketplace.Id : marketplace.Name!;
        Description = marketplace.Description ?? string.Empty;
        PluginCount = marketplace.PluginCount ?? 0;
        IsOfficial = marketplace.IsOfficial ?? false;
        LastUpdated = marketplace.LastUpdated;
        HasSilentOfflineNotice =
            (string.Equals(marketplace.Id, OfficialMarketplaceConstants.ClaudeOfficialId, StringComparison.OrdinalIgnoreCase)
             || string.Equals(marketplace.Id, OfficialMarketplaceConstants.ZAvaloniaPluginsId, StringComparison.OrdinalIgnoreCase))
            && marketplace.RefreshFailure is not null;
    }

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    public int PluginCount { get; }

    public bool IsOfficial { get; }

    public string? LastUpdated { get; }

    public bool HasSilentOfflineNotice { get; }

    public string Label => PluginCount > 0
        ? $"{Name}（{PluginCount}）"
        : HasSilentOfflineNotice ? $"{Name}（离线/限流，已静默跳过）" : Name;
}

/// <summary>One unified marketplace card entry (native client plugin, official/external store plugin, or restorable built-in).</summary>
public sealed partial class PluginStoreRowViewModel : ObservableObject
{
    public PluginStoreRowViewModel(
        PluginStoreEntryDto entry,
        bool isRestorableBuiltin = false,
        bool isInstalled = false,
        bool isEnabled = false)
    {
        Id = entry.ResolvedId;
        Name = entry.Name;
        Label = PluginDisplayCatalog.ResolveDisplayName(entry.ResolvedId, entry.Name, entry.Label);
        Marketplace = entry.Marketplace;
        Description = PluginDisplayCatalog.ResolveDescription(entry.ResolvedId, entry.Name, entry.ResolvedDescription);
        Category = entry.ResolvedCategory ?? string.Empty;
        Version = entry.Version ?? string.Empty;
        Author = entry.ResolvedAuthor ?? string.Empty;
        Homepage = entry.ResolvedHomepage ?? string.Empty;
        Tags = BuildTags(entry);
        ComponentTypes = entry.ComponentTypes ?? [];
        IsRestorableBuiltin = isRestorableBuiltin;
        IsInstalled = isInstalled || (entry.Installed == true && !isRestorableBuiltin);
        IsEnabled = isEnabled;
        HasUnsupportedWebviewUi = PluginCompatibilityHelper.HasUnsupportedWebviewUi(entry);
        IconKey = PluginDisplayCatalog.ResolveIconKey(entry.ResolvedId, entry.Name, entry.ResolvedCategory, isClientPlugin: false);
    }

    private PluginStoreRowViewModel(ClientPluginDescriptor descriptor, bool isInstalled, bool isEnabled)
    {
        Id = descriptor.Id;
        Name = descriptor.Id;
        Label = descriptor.Name;
        Marketplace = OfficialMarketplaceConstants.NativeClientMarketplaceId;
        Description = descriptor.Description;
        Category = descriptor.Category;
        Version = $"v{descriptor.Version}";
        Author = "ZCode Avalonia";
        Homepage = string.Empty;
        Tags = [descriptor.Category, "Z-Avalonia", "原生扩展"];
        ComponentTypes = descriptor.HasConfiguration ? ["native", "config"] : ["native"];
        IsClientPlugin = true;
        ClientPluginId = descriptor.Id;
        HasConfiguration = descriptor.HasConfiguration;
        IsInstalled = isInstalled;
        IsEnabled = isEnabled;
        HasUnsupportedWebviewUi = false;
        IconKey = PluginDisplayCatalog.ResolveIconKey(descriptor.Id, descriptor.Name, descriptor.Category, isClientPlugin: true);
    }

    private PluginStoreRowViewModel(PluginRowViewModel installed)
    {
        Id = installed.Id;
        Name = installed.Name;
        Label = installed.DisplayName;
        Marketplace = installed.Marketplace;
        Description = installed.Description;
        Category = string.Empty;
        Version = installed.Version;
        Author = installed.Author;
        Homepage = installed.Homepage;
        Tags = [];
        ComponentTypes = BuildInstalledComponentTypes(installed);
        IsClientPlugin = installed.IsClientPlugin;
        ClientPluginId = installed.IsClientPlugin ? installed.Id : null;
        HasConfiguration = installed.HasConfiguration;
        IsInstalled = true;
        IsEnabled = installed.Enabled;
        HasUnsupportedWebviewUi = installed.HasUnsupportedWebviewUi;
        IconKey = installed.IconKey;
    }

    private PluginStoreRowViewModel(PluginStoreRowViewModel source, bool isInstalled, bool isEnabled, PluginRowViewModel? installed)
    {
        Id = source.Id;
        Name = source.Name;
        Label = source.Label;
        Marketplace = source.Marketplace;
        Description = string.IsNullOrWhiteSpace(source.Description) ? (installed?.Description ?? string.Empty) : source.Description;
        Category = source.Category;
        Version = string.IsNullOrWhiteSpace(source.Version) ? (installed?.Version ?? string.Empty) : source.Version;
        Author = string.IsNullOrWhiteSpace(source.Author) ? (installed?.Author ?? string.Empty) : source.Author;
        Homepage = string.IsNullOrWhiteSpace(source.Homepage) ? (installed?.Homepage ?? string.Empty) : source.Homepage;
        Tags = source.Tags;
        ComponentTypes = source.ComponentTypes;
        IsClientPlugin = source.IsClientPlugin;
        ClientPluginId = source.ClientPluginId;
        HasConfiguration = source.HasConfiguration;
        IsRestorableBuiltin = false;
        IsInstalled = isInstalled;
        IsEnabled = isEnabled;
        HasUnsupportedWebviewUi = source.HasUnsupportedWebviewUi || (installed?.HasUnsupportedWebviewUi ?? false);
        IconKey = source.IconKey;
    }

    public string IconKey { get; }

    public static PluginStoreRowViewModel FromClientPlugin(
        ClientPluginDescriptor descriptor,
        bool isInstalled = false,
        bool isEnabled = false) =>
        new(descriptor, isInstalled, isEnabled);

    public static PluginStoreRowViewModel FromRestorableBuiltin(PluginStoreEntryDto entry) =>
        new(entry, isRestorableBuiltin: true, isInstalled: false, isEnabled: false);

    public static PluginStoreRowViewModel FromInstalledRow(PluginRowViewModel row) =>
        new(row);

    public PluginStoreRowViewModel WithInstallState(bool isInstalled, bool isEnabled, PluginRowViewModel? installed = null) =>
        new(this, isInstalled, isEnabled, installed);

    public string Id { get; }

    public bool IsClientPlugin { get; }

    public string? ClientPluginId { get; }

    public bool HasConfiguration { get; }

    public bool IsRestorableBuiltin { get; }

    public bool IsInstalled { get; }

    public bool IsEnabled { get; }

    public bool HasUnsupportedWebviewUi { get; }

    public string GroupKey =>
        IsClientPlugin ? PluginMarketplaceGroups.Native :
        string.Equals(Marketplace, OfficialMarketplaceConstants.ZAvaloniaPluginsId, StringComparison.OrdinalIgnoreCase)
            ? PluginMarketplaceGroups.ZAvaloniaCommunity :
        string.Equals(Marketplace, OfficialMarketplaceConstants.ZcodeOfficialId, StringComparison.OrdinalIgnoreCase)
            ? PluginMarketplaceGroups.ZcodeOfficial :
        string.Equals(Marketplace, OfficialMarketplaceConstants.ClaudeOfficialId, StringComparison.OrdinalIgnoreCase)
            ? PluginMarketplaceGroups.ClaudeOfficial :
        "custom";

    public string SourceBadgeLabel =>
        IsRestorableBuiltin ? "可恢复内置" :
        IsClientPlugin ? "Z-Avalonia 原生扩展" :
        string.Equals(Marketplace, OfficialMarketplaceConstants.ZAvaloniaPluginsId, StringComparison.OrdinalIgnoreCase)
            ? "Z-Avalonia 插件库" :
        string.Equals(Marketplace, OfficialMarketplaceConstants.ZcodeOfficialId, StringComparison.OrdinalIgnoreCase)
            ? "ZCode 官方" :
        string.Equals(Marketplace, OfficialMarketplaceConstants.ClaudeOfficialId, StringComparison.OrdinalIgnoreCase)
            ? "Claude 官方" :
        string.IsNullOrWhiteSpace(Marketplace) ? "第三方市场" : Marketplace;

    public string BadgeLabel => SourceBadgeLabel;

    public bool HasBadge => !string.IsNullOrWhiteSpace(SourceBadgeLabel);

    public string StatusBadgeLabel =>
        IsRestorableBuiltin ? "已移除内置" :
        !IsInstalled ? string.Empty :
        IsEnabled ? "已启用" : "已停用";

    public bool HasStatusBadge => !string.IsNullOrWhiteSpace(StatusBadgeLabel);

    public bool CanInstall => !IsInstalled && !IsRestorableBuiltin;

    public bool CanRestore => IsRestorableBuiltin;

    public bool CanConfigure => IsClientPlugin && HasConfiguration && IsInstalled;

    public string PrimaryActionLabel =>
        IsRestorableBuiltin ? "恢复内置" :
        IsInstalled ? "管理" : "安装";

    public string Name { get; }

    public string Label { get; }

    public string Marketplace { get; }

    public string Description { get; }

    public string Category { get; }

    public string Version { get; }

    public string Author { get; }

    public string Homepage { get; }

    public IReadOnlyList<string> Tags { get; }

    public IReadOnlyList<string> ComponentTypes { get; }

    public string TagsSummary => Tags.Count == 0 ? string.Empty : string.Join(" · ", Tags.Take(4));

    public bool HasTags => Tags.Count > 0;

    public string ComponentSummary => BuildComponentSummary(ComponentTypes, IsClientPlugin);

    public bool HasComponentSummary => !string.IsNullOrWhiteSpace(ComponentSummary);

    public string Subtitle => string.IsNullOrWhiteSpace(Category)
        ? $"{Marketplace} · {Version}"
        : $"{Marketplace} · {Category} · {Version}";

    public bool MatchesSearch(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var haystack = string.Join(' ',
            Name,
            Label,
            Id,
            Description,
            Category,
            Author,
            Marketplace,
            SourceBadgeLabel,
            string.Join(' ', Tags),
            string.Join(' ', ComponentTypes)).ToLowerInvariant();
        foreach (var token in query.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static string[] BuildTags(PluginStoreEntryDto entry)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? v)
        {
            if (!string.IsNullOrWhiteSpace(v) && seen.Add(v.Trim())) list.Add(v.Trim());
        }
        Add(entry.ResolvedCategory);
        if (entry.Tags is not null)
        {
            foreach (var t in entry.Tags) Add(t);
        }
        if (entry.Listing?.Tags is not null)
        {
            foreach (var t in entry.Listing.Tags) Add(t);
        }
        return list.ToArray();
    }

    private static string[] BuildInstalledComponentTypes(PluginRowViewModel installed)
    {
        var list = new List<string>();
        if (installed.SkillRootCount > 0) list.Add("skill");
        if (installed.McpServerNames.Length > 0) list.Add("mcp");
        if (installed.CommandRootCount > 0) list.Add("command");
        if (installed.HasUnsupportedWebviewUi) list.Add("ui");
        return list.ToArray();
    }

    private static string BuildComponentSummary(IReadOnlyList<string> types, bool isClientPlugin)
    {
        if (isClientPlugin) return "原生客户端扩展";
        if (types.Count == 0) return string.Empty;
        var labels = new List<string>();
        foreach (var raw in types)
        {
            var label = raw.Trim().ToLowerInvariant() switch
            {
                "skill" => "Skills",
                "mcp" => "MCP",
                "agent" => "Subagents",
                "hook" => "Hooks",
                "command" => "Commands",
                "ui" or "webview" or "ui_page" or "ui-page" => "Webview UI",
                _ => raw,
            };
            if (!labels.Contains(label, StringComparer.OrdinalIgnoreCase)) labels.Add(label);
        }
        return string.Join(" · ", labels);
    }
}
