using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services.ClientPlugins;

namespace ZCode.ViewModels.Settings;

/// <summary>Filter group keys for the unified plugin marketplace.</summary>
public static class PluginMarketplaceGroups
{
    public const string All = "all";
    public const string Native = "native";
    public const string ZAvaloniaCommunity = "z-avalonia-plugins";
    public const string ZcodeOfficial = "zcode-official";
    public const string ClaudeOfficial = "claude-official";
    public const string Restorable = "restorable";
}

/// <summary>
/// Unified plugin marketplace browsing:
/// - Official CDN auto-sync (<c>zcode-plugins-official</c>) with cooldown throttling
/// - Silent tolerance of GitHub (<c>claude-plugins-official</c>) offline/rate-limit failures
/// - 2-column card catalog, group filters, real-time multi-field search
/// - <c>plugins/describe</c> detail panel with honest Webview UI compatibility notice
/// - One-click <c>restorableBuiltins</c> restore
/// </summary>
public sealed partial class PluginsViewModel
{
    public static readonly TimeSpan OfficialSyncCooldown = TimeSpan.FromMinutes(10);

    private readonly List<PluginStoreRowViewModel> _cliRestorableBuiltins = [];
    private readonly List<PluginStoreRowViewModel> _cdnOfficialEntries = [];
    private readonly List<PluginStoreRowViewModel> _zAvaloniaCommunityEntries = [];
    private readonly List<PluginStoreRowViewModel> _unifiedMarketplaceCatalog = [];

    private DateTimeOffset? _lastOfficialSyncAttemptUtc;
    private bool _isSyncingOfficialCatalog;
    private bool _zAvaloniaSourceAutoAddAttempted;
    private bool _zAvaloniaSourceRemovedByUser;
    private CancellationTokenSource? _describeCts;
    private long _describeSeq;

    public ObservableCollection<PluginStoreRowViewModel> RestorableBuiltins { get; } = [];

    public ObservableCollection<PluginStoreRowViewModel> FilteredMarketplaceItems { get; } = [];

    [ObservableProperty]
    public partial string MarketplaceSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ActiveMarketplaceGroup { get; set; } = PluginMarketplaceGroups.All;

    [ObservableProperty]
    public partial bool IsSyncingMarketplace { get; set; }

    [ObservableProperty]
    public partial string OfficialSyncStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial PluginDetailViewModel? SelectedDetail { get; set; }

    [ObservableProperty]
    public partial bool IsDetailPanelOpen { get; set; }

    [ObservableProperty]
    public partial bool IsDetailLoading { get; set; }

    [ObservableProperty]
    public partial string? DetailError { get; set; }

    public bool IsAllGroup => ActiveMarketplaceGroup == PluginMarketplaceGroups.All;
    public bool IsNativeGroup => ActiveMarketplaceGroup == PluginMarketplaceGroups.Native;
    public bool IsZAvaloniaCommunityGroup => ActiveMarketplaceGroup == PluginMarketplaceGroups.ZAvaloniaCommunity;
    public bool IsZcodeOfficialGroup => ActiveMarketplaceGroup == PluginMarketplaceGroups.ZcodeOfficial;
    public bool IsClaudeOfficialGroup => ActiveMarketplaceGroup == PluginMarketplaceGroups.ClaudeOfficial;
    public bool IsRestorableGroup => ActiveMarketplaceGroup == PluginMarketplaceGroups.Restorable;

    public int AllMarketplaceCount => _unifiedMarketplaceCatalog.Count;

    public int NativeMarketplaceCount =>
        _unifiedMarketplaceCatalog.Count(i => i.GroupKey == PluginMarketplaceGroups.Native);

    public int ZAvaloniaCommunityMarketplaceCount =>
        _unifiedMarketplaceCatalog.Count(i => i.GroupKey == PluginMarketplaceGroups.ZAvaloniaCommunity);

    public int ZcodeOfficialMarketplaceCount =>
        _unifiedMarketplaceCatalog.Count(i => i.GroupKey == PluginMarketplaceGroups.ZcodeOfficial);

    public int ClaudeOfficialMarketplaceCount =>
        _unifiedMarketplaceCatalog.Count(i => i.GroupKey == PluginMarketplaceGroups.ClaudeOfficial);

    public int RestorableBuiltinsCount => RestorableBuiltins.Count;

    public bool HasFilteredMarketplaceItems => FilteredMarketplaceItems.Count > 0;

    public bool HasDetailError => !string.IsNullOrWhiteSpace(DetailError);

    public bool ShowDetailEmptyComponents =>
        SelectedDetail is { HasComponents: false } && !IsDetailLoading && !HasDetailError;

    public bool HasOfficialSyncStatus => !string.IsNullOrWhiteSpace(OfficialSyncStatusText);

    partial void OnMarketplaceSearchQueryChanged(string value) => ApplyMarketplaceFilter();

    partial void OnActiveMarketplaceGroupChanged(string value)
    {
        OnPropertyChanged(nameof(IsAllGroup));
        OnPropertyChanged(nameof(IsNativeGroup));
        OnPropertyChanged(nameof(IsZAvaloniaCommunityGroup));
        OnPropertyChanged(nameof(IsZcodeOfficialGroup));
        OnPropertyChanged(nameof(IsClaudeOfficialGroup));
        OnPropertyChanged(nameof(IsRestorableGroup));
        ApplyMarketplaceFilter();
    }

    partial void OnSelectedDetailChanged(PluginDetailViewModel? value) =>
        OnPropertyChanged(nameof(ShowDetailEmptyComponents));

    partial void OnIsDetailLoadingChanged(bool value) =>
        OnPropertyChanged(nameof(ShowDetailEmptyComponents));

    partial void OnDetailErrorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasDetailError));
        OnPropertyChanged(nameof(ShowDetailEmptyComponents));
    }

    partial void OnOfficialSyncStatusTextChanged(string value) => OnPropertyChanged(nameof(HasOfficialSyncStatus));

    [RelayCommand]
    public void SelectMarketplaceGroup(string? group)
    {
        ActiveMarketplaceGroup = string.IsNullOrWhiteSpace(group)
            ? PluginMarketplaceGroups.All
            : group.Trim();
    }

    [RelayCommand]
    public Task RefreshOfficialMarketplaceAsync(CancellationToken ct = default) =>
        SyncOfficialMarketplaceAsync(force: true, ct);

    /// <summary>
    /// Automatically syncs the official CDN marketplace (<c>zcode-plugins-official</c>) cleanly,
    /// throttled by <see cref="OfficialSyncCooldown"/> unless <paramref name="force"/> is true.
    /// Offline/GitHub failures are tolerated without breaking the UI.
    /// </summary>
    public async Task SyncOfficialMarketplaceAsync(bool force = false, CancellationToken ct = default)
    {
        if (_isSyncingOfficialCatalog) return;
        IsSyncingMarketplace = true;
        try
        {
            var agentUpdated = await SyncOfficialMarketplaceCoreAsync(force, ct).ConfigureAwait(true);
            if (agentUpdated && _plugins is not null)
            {
                await LoadFromAgentCoreAsync(ct).ConfigureAwait(true);
            }
            RebuildAllPluginLists();
        }
        finally
        {
            IsSyncingMarketplace = false;
        }
    }

    private async Task<bool> SyncOfficialMarketplaceCoreAsync(bool force, CancellationToken ct)
    {
        if (_isSyncingOfficialCatalog) return false;
        var now = _utcNow();
        if (!force && _lastOfficialSyncAttemptUtc is { } last && (now - last) < OfficialSyncCooldown)
        {
            return false;
        }

        _isSyncingOfficialCatalog = true;
        _lastOfficialSyncAttemptUtc = now;
        var agentUpdated = false;
        var zAvaloniaAgentSynced = false;
        var zcodeAgentSynced = false;

        try
        {
            // 1. Ensure our default Z-Avalonia-Plugins marketplace source is registered in the agent
            //    (unless the user explicitly removed it this session), or refresh it if already present.
            if (_plugins is not null && !_zAvaloniaSourceRemovedByUser)
            {
                var hasZAvalonia = Marketplaces.Any(m =>
                    string.Equals(m.Id, OfficialMarketplaceConstants.ZAvaloniaPluginsId, StringComparison.OrdinalIgnoreCase));
                if (!hasZAvalonia && (force || !_zAvaloniaSourceAutoAddAttempted))
                {
                    _zAvaloniaSourceAutoAddAttempted = true;
                    try
                    {
                        await _plugins
                            .AddMarketplaceAsync(OfficialMarketplaceConstants.ZAvaloniaPluginsRepoSource, _workspace?.Invoke(), ct)
                            .ConfigureAwait(true);
                        agentUpdated = true;
                        zAvaloniaAgentSynced = true;
                    }
                    catch
                    {
                        // Offline or GitHub unreachable: fall through cleanly to direct catalog / cached list.
                    }
                }
                else if (hasZAvalonia)
                {
                    try
                    {
                        await _plugins
                            .UpdateMarketplaceAsync(OfficialMarketplaceConstants.ZAvaloniaPluginsId, _workspace?.Invoke(), ct)
                            .ConfigureAwait(true);
                        agentUpdated = true;
                        zAvaloniaAgentSynced = true;
                    }
                    catch
                    {
                        // Silently tolerate GitHub offline / rate-limit failures.
                    }
                }
            }

            // 2. If the agent knows `zcode-plugins-official`, ask it to refresh from official CDN.
            if (_plugins is not null &&
                Marketplaces.Any(m => string.Equals(m.Id, OfficialMarketplaceConstants.ZcodeOfficialId, StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    await _plugins
                        .UpdateMarketplaceAsync(OfficialMarketplaceConstants.ZcodeOfficialId, _workspace?.Invoke(), ct)
                        .ConfigureAwait(true);
                    agentUpdated = true;
                    zcodeAgentSynced = true;
                }
                catch
                {
                    // Offline or transient failure: fall through cleanly to direct CDN or cached list.
                }
            }

            // 3. Fetch public default catalogs directly (ZCode official CDN + Z-Avalonia-Plugins GitHub raw)
            //    so browsing works even before the agent marketplace cache syncs.
            if (_officialCatalogClient is not null)
            {
                await SyncOfficialCdnCatalogCoreAsync(force: true, ct).ConfigureAwait(true);
            }
            else if (zAvaloniaAgentSynced || zcodeAgentSynced)
            {
                var synced = new List<string>(2);
                if (zAvaloniaAgentSynced) synced.Add("Z-Avalonia 插件库");
                if (zcodeAgentSynced) synced.Add("ZCode 官方市场");
                OfficialSyncStatusText = $"已同步：{string.Join(" · ", synced)}";
            }
            return agentUpdated;
        }
        finally
        {
            _isSyncingOfficialCatalog = false;
        }
    }

    private async Task SyncOfficialCdnCatalogGuardedAsync(bool force, CancellationToken ct)
    {
        if (_isSyncingOfficialCatalog) return;
        _isSyncingOfficialCatalog = true;
        try
        {
            await SyncOfficialCdnCatalogCoreAsync(force, ct).ConfigureAwait(true);
        }
        finally
        {
            _isSyncingOfficialCatalog = false;
        }
    }

    private async Task SyncOfficialCdnCatalogCoreAsync(bool force, CancellationToken ct)
    {
        if (_officialCatalogClient is null) return;
        var now = _utcNow();
        if (!force && _lastOfficialSyncAttemptUtc is { } last && (now - last) < OfficialSyncCooldown)
        {
            return;
        }
        _lastOfficialSyncAttemptUtc = now;

        var zcodeSynced = false;
        var zAvaloniaSynced = false;

        try
        {
            var result = await _officialCatalogClient
                .FetchAsync(OfficialMarketplaceConstants.ZcodeOfficialCdnUrl, ct)
                .ConfigureAwait(true);

            if (result.Succeeded)
            {
                zcodeSynced = true;
                _cdnOfficialEntries.Clear();
                foreach (var entry in result.Plugins)
                {
                    _cdnOfficialEntries.Add(new PluginStoreRowViewModel(entry));
                }
            }
        }
        catch
        {
            // Tolerate ZCode CDN offline cleanly.
        }

        if (!_zAvaloniaSourceRemovedByUser)
        {
            try
            {
                var zAvaloniaResult = await _officialCatalogClient
                    .FetchAsync(OfficialMarketplaceConstants.ZAvaloniaPluginsCatalogUrl, ct)
                    .ConfigureAwait(true);

                if (zAvaloniaResult.Succeeded)
                {
                    zAvaloniaSynced = true;
                    _zAvaloniaCommunityEntries.Clear();
                    foreach (var entry in zAvaloniaResult.Plugins)
                    {
                        _zAvaloniaCommunityEntries.Add(new PluginStoreRowViewModel(entry));
                    }
                }
            }
            catch
            {
                // Silently tolerate GitHub raw offline / rate-limit failures.
            }
        }

        if (zcodeSynced || zAvaloniaSynced)
        {
            var parts = new List<string>(2);
            if (zAvaloniaSynced)
            {
                parts.Add(_zAvaloniaCommunityEntries.Count > 0
                    ? $"Z-Avalonia 插件库（{_zAvaloniaCommunityEntries.Count}）"
                    : "Z-Avalonia 插件库");
            }
            if (zcodeSynced)
            {
                parts.Add(_cdnOfficialEntries.Count > 0
                    ? $"ZCode 官方 CDN（{_cdnOfficialEntries.Count}）"
                    : "ZCode 官方 CDN");
            }
            OfficialSyncStatusText = $"已同步：{string.Join(" · ", parts)}";
        }
        else if (string.IsNullOrWhiteSpace(OfficialSyncStatusText))
        {
            OfficialSyncStatusText = "远端默认市场离线（显示本地已缓存与原生扩展）";
        }
    }

    [RelayCommand]
    public async Task RestoreBuiltinEntryAsync(PluginStoreRowViewModel? entry, CancellationToken ct = default)
    {
        if (_plugins is null || entry is null) return;
        string? restoreStatus = null;
        await RunAsync(async () =>
        {
            var result = await _plugins.RestoreBuiltinAsync(entry.Id, _workspace?.Invoke(), ct)
                .ConfigureAwait(true);
            var visibleDiagnostics = FilterUserFacingDiagnostics(result.Diagnostics);
            restoreStatus = visibleDiagnostics.Count > 0
                ? $"恢复内置 {entry.Label}：{visibleDiagnostics[0].Message}"
                : $"已一键恢复内置插件 {entry.Label}";
            StatusText = restoreStatus;
        }, ct).ConfigureAwait(true);
        await LoadAsync(ct).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(restoreStatus))
        {
            StatusText = restoreStatus;
        }
    }

    [RelayCommand]
    public async Task OpenPluginDetailAsync(PluginStoreRowViewModel? entry, CancellationToken ct = default)
    {
        if (entry is null) return;
        CancelPendingDescribe();
        var seq = Interlocked.Increment(ref _describeSeq);
        DetailError = null;
        IsDetailPanelOpen = true;

        var installedMatch = Plugins.FirstOrDefault(p =>
            string.Equals(p.Id, entry.Id, StringComparison.OrdinalIgnoreCase)
            || (string.Equals(p.Name, entry.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Marketplace, entry.Marketplace, StringComparison.OrdinalIgnoreCase)));

        if (entry.IsClientPlugin && _clientPlugins is not null && !string.IsNullOrWhiteSpace(entry.ClientPluginId))
        {
            var descriptor = ClientPluginRegistry.FindDescriptor(entry.ClientPluginId);
            if (descriptor is not null)
            {
                var state = _clientPlugins.GetState(descriptor.Id);
                SelectedDetail = PluginDetailViewModel.FromClientPlugin(descriptor, state.Installed, state.Enabled);
                IsDetailLoading = false;
                return;
            }
        }

        var detail = PluginDetailViewModel.FromStoreEntry(entry, installedMatch);
        SelectedDetail = detail;

        if (_plugins is null || string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Marketplace))
        {
            IsDetailLoading = false;
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _describeCts = cts;
        IsDetailLoading = true;
        try
        {
            var described = await _plugins
                .DescribeAsync(entry.Name, entry.Marketplace, _workspace?.Invoke(), cts.Token)
                .ConfigureAwait(true);

            if (seq != Volatile.Read(ref _describeSeq) || cts.IsCancellationRequested)
            {
                return;
            }

            detail.ApplyDescribeResult(described);
            OnPropertyChanged(nameof(ShowDetailEmptyComponents));
        }
        catch (OperationCanceledException)
        {
            // Superseded by another card selection or panel close.
        }
        catch (Exception ex)
        {
            if (seq == Volatile.Read(ref _describeSeq))
            {
                if (!IsToleratedClaudeMarketplaceFailure(entry.Marketplace, ex.Message))
                {
                    DetailError = "无法读取组件详情：" + ex.Message;
                }
            }
        }
        finally
        {
            if (seq == Volatile.Read(ref _describeSeq))
            {
                IsDetailLoading = false;
            }
        }
    }

    [RelayCommand]
    public async Task OpenInstalledDetailAsync(PluginRowViewModel? plugin, CancellationToken ct = default)
    {
        if (plugin is null) return;
        var storeRow = _unifiedMarketplaceCatalog.FirstOrDefault(i =>
            string.Equals(i.Id, plugin.Id, StringComparison.OrdinalIgnoreCase))
            ?? PluginStoreRowViewModel.FromInstalledRow(plugin);
        await OpenPluginDetailAsync(storeRow, ct).ConfigureAwait(true);
    }

    [RelayCommand]
    public void CloseDetailPanel()
    {
        CancelPendingDescribe();
        IsDetailPanelOpen = false;
        IsDetailLoading = false;
        DetailError = null;
    }

    [RelayCommand]
    public async Task InstallSelectedDetailAsync(CancellationToken ct = default)
    {
        if (SelectedDetail is not { } detail) return;
        var match = _unifiedMarketplaceCatalog.FirstOrDefault(i =>
            string.Equals(i.Id, detail.Id, StringComparison.OrdinalIgnoreCase))
            ?? Available.FirstOrDefault(i => string.Equals(i.Id, detail.Id, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
        {
            await InstallEntryAsync(match, ct).ConfigureAwait(true);
        }
        else if (!detail.IsClientPlugin && _plugins is not null)
        {
            InstallPluginName = detail.Name;
            InstallMarketplace = detail.Marketplace;
            await InstallAsync(ct).ConfigureAwait(true);
        }
        RefreshSelectedDetailLiveState();
    }

    [RelayCommand]
    public async Task RestoreSelectedDetailAsync(CancellationToken ct = default)
    {
        if (SelectedDetail is not { IsRestorableBuiltin: true } detail) return;
        var match = RestorableBuiltins.FirstOrDefault(i =>
            string.Equals(i.Id, detail.Id, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            await RestoreBuiltinEntryAsync(match, ct).ConfigureAwait(true);
        }
        else if (_plugins is not null)
        {
            await RunAsync(async () =>
            {
                await _plugins.RestoreBuiltinAsync(detail.Id, _workspace?.Invoke(), ct).ConfigureAwait(true);
                StatusText = $"已一键恢复内置插件 {detail.DisplayName}";
            }, ct).ConfigureAwait(true);
            await LoadAsync(ct).ConfigureAwait(true);
        }
        RefreshSelectedDetailLiveState();
    }

    [RelayCommand]
    public async Task ToggleSelectedDetailEnabledAsync(CancellationToken ct = default)
    {
        if (SelectedDetail is not { IsInstalled: true } detail) return;
        var installed = Plugins.FirstOrDefault(p => string.Equals(p.Id, detail.Id, StringComparison.OrdinalIgnoreCase));
        if (installed is null) return;
        await ToggleEnabledAsync(installed, ct).ConfigureAwait(true);
        RefreshSelectedDetailLiveState();
    }

    [RelayCommand]
    public async Task UninstallSelectedDetailAsync(CancellationToken ct = default)
    {
        if (SelectedDetail is not { IsInstalled: true } detail) return;
        var installed = Plugins.FirstOrDefault(p => string.Equals(p.Id, detail.Id, StringComparison.OrdinalIgnoreCase));
        if (installed is null) return;
        await UninstallPluginAsync(installed, ct).ConfigureAwait(true);
        RefreshSelectedDetailLiveState();
    }

    [RelayCommand]
    public void ConfigureSelectedDetail()
    {
        if (SelectedDetail is not { IsInstalled: true } detail) return;
        var installed = Plugins.FirstOrDefault(p => string.Equals(p.Id, detail.Id, StringComparison.OrdinalIgnoreCase));
        if (installed is null) return;
        if (installed.IsClientPlugin && installed.HasConfiguration)
        {
            IsMarketplaceOpen = false;
            OpenConfigurePlugin(installed);
        }
    }

    [RelayCommand]
    public async Task UpdateSelectedDetailAsync(CancellationToken ct = default)
    {
        if (SelectedDetail is not { IsInstalled: true, IsClientPlugin: false } detail) return;
        var installed = Plugins.FirstOrDefault(p => string.Equals(p.Id, detail.Id, StringComparison.OrdinalIgnoreCase));
        if (installed is null) return;
        await UpdatePluginAsync(installed, ct).ConfigureAwait(true);
        RefreshSelectedDetailLiveState();
    }

    private void RebuildUnifiedMarketplaceCatalog(Dictionary<string, PluginRowViewModel> installedCliById)
    {
        _unifiedMarketplaceCatalog.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Z-Avalonia native client extensions (always browsable in unified marketplace).
        if (_clientPlugins is not null)
        {
            foreach (var desc in _clientPlugins.Catalog)
            {
                var state = _clientPlugins.GetState(desc.Id);
                var row = PluginStoreRowViewModel.FromClientPlugin(desc, state.Installed, state.Enabled);
                if (seen.Add(row.Id))
                {
                    _unifiedMarketplaceCatalog.Add(row);
                }
            }
        }

        // 2. Agent-provided available plugins (mark live installed/enabled state from _cliPlugins).
        foreach (var cli in _cliAvailable)
        {
            if (!seen.Add(cli.Id)) continue;
            if (installedCliById.TryGetValue(cli.Id, out var inst))
            {
                _unifiedMarketplaceCatalog.Add(cli.WithInstallState(isInstalled: true, isEnabled: inst.Enabled, installed: inst));
            }
            else
            {
                _unifiedMarketplaceCatalog.Add(cli);
            }
        }

        // 3. Default Z-Avalonia-Plugins catalog entries not already returned by agent.
        if (!_zAvaloniaSourceRemovedByUser)
        {
            foreach (var community in _zAvaloniaCommunityEntries)
            {
                if (!seen.Add(community.Id)) continue;
                if (installedCliById.TryGetValue(community.Id, out var inst))
                {
                    _unifiedMarketplaceCatalog.Add(community.WithInstallState(isInstalled: true, isEnabled: inst.Enabled, installed: inst));
                }
                else
                {
                    _unifiedMarketplaceCatalog.Add(community);
                }
            }
        }

        // 4. Official CDN catalog entries not already returned by agent.
        foreach (var cdn in _cdnOfficialEntries)
        {
            if (!seen.Add(cdn.Id)) continue;
            if (installedCliById.TryGetValue(cdn.Id, out var inst))
            {
                _unifiedMarketplaceCatalog.Add(cdn.WithInstallState(isInstalled: true, isEnabled: inst.Enabled, installed: inst));
            }
            else
            {
                _unifiedMarketplaceCatalog.Add(cdn);
            }
        }

        // 5. Restorable built-in plugins (removed built-ins with one-click restore).
        foreach (var builtin in _cliRestorableBuiltins)
        {
            if (seen.Add(builtin.Id))
            {
                _unifiedMarketplaceCatalog.Add(builtin);
            }
        }

        // 6. Installed CLI plugins that weren't present in available/CDN lists.
        foreach (var inst in _cliPlugins)
        {
            if (seen.Add(inst.Id))
            {
                _unifiedMarketplaceCatalog.Add(PluginStoreRowViewModel.FromInstalledRow(inst));
            }
        }

        OnPropertyChanged(nameof(AllMarketplaceCount));
        OnPropertyChanged(nameof(NativeMarketplaceCount));
        OnPropertyChanged(nameof(ZAvaloniaCommunityMarketplaceCount));
        OnPropertyChanged(nameof(ZcodeOfficialMarketplaceCount));
        OnPropertyChanged(nameof(ClaudeOfficialMarketplaceCount));
        OnPropertyChanged(nameof(RestorableBuiltinsCount));

        ApplyMarketplaceFilter();
    }

    private void ApplyMarketplaceFilter()
    {
        var query = MarketplaceSearchQuery?.Trim() ?? string.Empty;
        FilteredMarketplaceItems.Clear();

        IEnumerable<PluginStoreRowViewModel> source = ActiveMarketplaceGroup switch
        {
            PluginMarketplaceGroups.Native =>
                _unifiedMarketplaceCatalog.Where(i => i.GroupKey == PluginMarketplaceGroups.Native),
            PluginMarketplaceGroups.ZAvaloniaCommunity =>
                _unifiedMarketplaceCatalog.Where(i => i.GroupKey == PluginMarketplaceGroups.ZAvaloniaCommunity),
            PluginMarketplaceGroups.ZcodeOfficial =>
                _unifiedMarketplaceCatalog.Where(i => i.GroupKey == PluginMarketplaceGroups.ZcodeOfficial),
            PluginMarketplaceGroups.ClaudeOfficial =>
                _unifiedMarketplaceCatalog.Where(i => i.GroupKey == PluginMarketplaceGroups.ClaudeOfficial),
            PluginMarketplaceGroups.Restorable =>
                RestorableBuiltins,
            _ => _unifiedMarketplaceCatalog,
        };

        foreach (var item in source)
        {
            if (item.MatchesSearch(query))
            {
                FilteredMarketplaceItems.Add(item);
            }
        }

        OnPropertyChanged(nameof(HasFilteredMarketplaceItems));
    }

    private void RefreshSelectedDetailLiveState()
    {
        if (SelectedDetail is not { } detail) return;

        if (detail.IsClientPlugin && _clientPlugins is not null && !string.IsNullOrWhiteSpace(detail.ClientPluginId))
        {
            var state = _clientPlugins.GetState(detail.ClientPluginId);
            detail.UpdateInstallState(state.Installed, state.Enabled, isRestorableBuiltin: false);
            return;
        }

        var installed = Plugins.FirstOrDefault(p =>
            string.Equals(p.Id, detail.Id, StringComparison.OrdinalIgnoreCase));
        var isRestorable = RestorableBuiltins.Any(r =>
            string.Equals(r.Id, detail.Id, StringComparison.OrdinalIgnoreCase));

        detail.UpdateInstallState(
            isInstalled: installed is not null,
            isEnabled: installed?.Enabled ?? false,
            isRestorableBuiltin: isRestorable && installed is null);
    }

    private void CancelPendingDescribe()
    {
        var cts = Interlocked.Exchange(ref _describeCts, null);
        if (cts is null) return;
        try { cts.Cancel(); }
        catch { /* ignore */ }
        cts.Dispose();
    }

    internal static bool IsToleratedClaudeMarketplaceFailure(string? targetId, string? text)
    {
        if (string.Equals(targetId, OfficialMarketplaceConstants.ClaudeOfficialId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains(OfficialMarketplaceConstants.ClaudeOfficialId, StringComparison.OrdinalIgnoreCase)
            || text.Contains("anthropics/claude-plugins-official", StringComparison.OrdinalIgnoreCase);
    }

    private static List<PluginDiagnosticDto> FilterUserFacingDiagnostics(PluginDiagnosticDto[] diagnostics)
    {
        var list = new List<PluginDiagnosticDto>();
        foreach (var d in diagnostics)
        {
            if (IsToleratedClaudeMarketplaceFailure(d.PluginId, d.Message)
                || IsToleratedClaudeMarketplaceFailure(d.Code, d.Message))
            {
                continue;
            }
            list.Add(d);
        }
        return list;
    }

    private static int CountUserFacingDiagnostics(PluginDiagnosticDto[] diagnostics) =>
        FilterUserFacingDiagnostics(diagnostics).Count;
}

/// <summary>Helpers to detect Webview / Electron UI page declarations honestly.</summary>
public static class PluginCompatibilityHelper
{
    public const string WebviewCompatibilityMessage =
        "兼容提示：该插件声明了 Webview / Electron UI 页面。ZCode Avalonia 支持其 Skills / MCP / Hooks / Agent 能力，但不加载 <webview> UI 页面。";

    public static bool HasUnsupportedWebviewUi(PluginInfoDto plugin)
    {
        if (plugin.UiSurfaces is { Length: > 0 }) return true;
        return HasUiComponentGroup(plugin.Components);
    }

    public static bool HasUnsupportedWebviewUi(PluginStoreEntryDto entry)
    {
        if (HasUiComponentType(entry.ComponentTypes)) return true;
        if (entry.Listing is { } listing)
        {
            if (listing.UiPages is { Length: > 0 }) return true;
            if (listing.UiSurfaces is { Length: > 0 }) return true;
            if (IsTruthyJson(listing.Webview)) return true;
        }
        return false;
    }

    public static bool HasUnsupportedWebviewUi(PluginsDescribeResult described)
    {
        if (HasUiComponentGroup(described.Components)) return true;
        if (described.Metadata.ValueKind == JsonValueKind.Object)
        {
            if (TryGetNonEmptyProperty(described.Metadata, "uiPages")
                || TryGetNonEmptyProperty(described.Metadata, "uiSurfaces")
                || TryGetNonEmptyProperty(described.Metadata, "webview"))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasUiComponentType(string[]? types)
    {
        if (types is null) return false;
        foreach (var t in types)
        {
            if (IsUiKind(t)) return true;
        }
        return false;
    }

    private static bool HasUiComponentGroup(JsonElement[]? components)
    {
        if (components is null) return false;
        foreach (var group in components)
        {
            if (group.ValueKind != JsonValueKind.Object) continue;
            if (group.TryGetProperty("kind", out var kindProp)
                && kindProp.ValueKind == JsonValueKind.String
                && IsUiKind(kindProp.GetString()))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsUiKind(string? kind) =>
        !string.IsNullOrWhiteSpace(kind) && kind.Trim().ToLowerInvariant() is
            "ui" or "webview" or "ui_page" or "ui-page" or "uipage" or "uisurface" or "ui_surface";

    private static bool TryGetNonEmptyProperty(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return IsTruthyJson(prop.Value);
            }
        }
        return false;
    }

    private static bool IsTruthyJson(JsonElement? el)
    {
        if (!el.HasValue) return false;
        return el.Value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => !string.IsNullOrWhiteSpace(el.Value.GetString()),
            JsonValueKind.Array => el.Value.GetArrayLength() > 0,
            JsonValueKind.Object => el.Value.EnumerateObject().MoveNext(),
            _ => false,
        };
    }
}

/// <summary>One component item shown inside a plugin detail group.</summary>
public sealed class PluginComponentItemViewModel(string name, string? description = null)
{
    public string Name { get; } = name;
    public string Description { get; } = description ?? string.Empty;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
}

/// <summary>One component category group (Skills / MCP / Subagents / Hooks / Commands / UI pages).</summary>
public sealed class PluginComponentGroupViewModel(
    string kind,
    string title,
    IReadOnlyList<PluginComponentItemViewModel> items,
    bool isUnsupportedUiGroup = false)
{
    public string Kind { get; } = kind;
    public string Title { get; } = title;
    public IReadOnlyList<PluginComponentItemViewModel> Items { get; } = items;
    public int Count => Items.Count;
    public string HeaderLabel => $"{Title}（{Count}）";
    public bool IsUnsupportedUiGroup { get; } = isUnsupportedUiGroup;
}

/// <summary>Detail panel state for a selected plugin (native client extension or external marketplace plugin).</summary>
public sealed partial class PluginDetailViewModel : ObservableObject
{
    private PluginDetailViewModel(
        string id,
        string name,
        string displayName,
        string version,
        string marketplace,
        string sourceBadgeLabel,
        string category,
        string author,
        string homepage,
        string description,
        IReadOnlyList<string> tags,
        bool isClientPlugin,
        string? clientPluginId,
        bool hasConfiguration,
        bool isInstalled,
        bool isEnabled,
        bool isRestorableBuiltin,
        bool hasUnsupportedWebviewUi)
    {
        Id = id;
        Name = name;
        DisplayName = displayName;
        Version = version;
        Marketplace = marketplace;
        SourceBadgeLabel = sourceBadgeLabel;
        Category = category;
        Author = author;
        Homepage = homepage;
        Description = description;
        Tags = tags;
        IsClientPlugin = isClientPlugin;
        ClientPluginId = clientPluginId;
        HasConfiguration = hasConfiguration;
        IsInstalled = isInstalled;
        IsEnabled = isEnabled;
        IsRestorableBuiltin = isRestorableBuiltin;
        HasUnsupportedWebviewUi = hasUnsupportedWebviewUi;
    }

    public string Id { get; }
    public string Name { get; }
    public string DisplayName { get; }
    public string IconKey => PluginDisplayCatalog.ResolveIconKey(Id, Name, Category, IsClientPlugin);
    public string Marketplace { get; }
    public string SourceBadgeLabel { get; }
    public string Category { get; }
    public IReadOnlyList<string> Tags { get; }
    public bool IsClientPlugin { get; }
    public string? ClientPluginId { get; }
    public bool HasConfiguration { get; }

    [ObservableProperty] public partial string Version { get; set; }
    [ObservableProperty] public partial string Author { get; set; }
    [ObservableProperty] public partial string Homepage { get; set; }
    [ObservableProperty] public partial string Description { get; set; }
    [ObservableProperty] public partial bool IsInstalled { get; set; }
    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial bool IsRestorableBuiltin { get; set; }
    [ObservableProperty] public partial bool HasUnsupportedWebviewUi { get; set; }

    public ObservableCollection<PluginComponentGroupViewModel> Components { get; } = [];
    public ObservableCollection<string> Diagnostics { get; } = [];

    public bool HasCategory => !string.IsNullOrWhiteSpace(Category);
    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);
    public bool HasHomepage => !string.IsNullOrWhiteSpace(Homepage);
    public bool HasTags => Tags.Count > 0;
    public string TagsSummary => string.Join(" · ", Tags);
    public bool HasComponents => Components.Count > 0;
    public bool HasDiagnostics => Diagnostics.Count > 0;
    public bool CanInstall => !IsInstalled && !IsRestorableBuiltin;
    public bool CanRestore => IsRestorableBuiltin && !IsInstalled;
    public bool CanToggleEnabled => IsInstalled;
    public bool CanUninstall => IsInstalled;
    public bool CanConfigure => IsInstalled && IsClientPlugin && HasConfiguration;
    public bool CanUpdate => IsInstalled && !IsClientPlugin;
    public string ToggleEnabledLabel => IsEnabled ? "停用" : "启用";
    public string StateLabel => IsRestorableBuiltin ? "已移除内置" : !IsInstalled ? "未安装" : IsEnabled ? "已启用" : "已停用";
    public string WebviewCompatibilityNotice => PluginCompatibilityHelper.WebviewCompatibilityMessage;

    partial void OnAuthorChanged(string value) => OnPropertyChanged(nameof(HasAuthor));
    partial void OnHomepageChanged(string value) => OnPropertyChanged(nameof(HasHomepage));

    public void UpdateInstallState(bool isInstalled, bool isEnabled, bool isRestorableBuiltin)
    {
        IsInstalled = isInstalled;
        IsEnabled = isEnabled;
        IsRestorableBuiltin = isRestorableBuiltin;
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanRestore));
        OnPropertyChanged(nameof(CanToggleEnabled));
        OnPropertyChanged(nameof(CanUninstall));
        OnPropertyChanged(nameof(CanConfigure));
        OnPropertyChanged(nameof(CanUpdate));
        OnPropertyChanged(nameof(ToggleEnabledLabel));
        OnPropertyChanged(nameof(StateLabel));
    }

    public static PluginDetailViewModel FromClientPlugin(
        ClientPluginDescriptor descriptor,
        bool isInstalled,
        bool isEnabled)
    {
        var vm = new PluginDetailViewModel(
            id: descriptor.Id,
            name: descriptor.Id,
            displayName: descriptor.Name,
            version: $"v{descriptor.Version}",
            marketplace: OfficialMarketplaceConstants.NativeClientMarketplaceId,
            sourceBadgeLabel: "Z-Avalonia 原生扩展",
            category: descriptor.Category,
            author: "ZCode Avalonia",
            homepage: string.Empty,
            description: descriptor.Description,
            tags: [descriptor.Category, "Z-Avalonia", "原生扩展"],
            isClientPlugin: true,
            clientPluginId: descriptor.Id,
            hasConfiguration: descriptor.HasConfiguration,
            isInstalled: isInstalled,
            isEnabled: isEnabled,
            isRestorableBuiltin: false,
            hasUnsupportedWebviewUi: false);

        var items = descriptor.Id switch
        {
            ClientPluginIds.SystemMonitor => new[]
            {
                new PluginComponentItemViewModel("顶栏系统资源监控胶囊", "实时采样整机 / ZCode 进程 CPU、内存、磁盘、网络与温度；卸载后零后台采样。"),
            },
            ClientPluginIds.ContextInsights => new[]
            {
                new PluginComponentItemViewModel("上下文洞察工作台页", "在左侧栏与命令面板注册 Token 用量、模型分布、会话成本与按日趋势视图。"),
            },
            ClientPluginIds.AutonomousDecision => new[]
            {
                new PluginComponentItemViewModel("自主模式决策门控", "硬规则快速通道 + 标准 POST /v1/decisions 决策模型 + 连续拦截熔断兜底。"),
            },
            ClientPluginIds.WebPreviewStudio => new[]
            {
                new PluginComponentItemViewModel("控制台与运行时报错捕获", "在 WebView 预览中自动捕获 error / unhandledrejection / console.error，一键插入输入框发给 Agent 修复。"),
                new PluginComponentItemViewModel("本地 Dev Server 实时预览面板", "右侧抽屉新增受限回环（localhost / 127.0.0.1 / [::1]）实时预览页签，复用单实例 WebView 与空闲自动回收。"),
            },
            _ => [new PluginComponentItemViewModel(descriptor.Name, descriptor.Description)],
        };
        vm.Components.Add(new PluginComponentGroupViewModel("native", "原生客户端扩展能力", items));
        vm.OnPropertyChanged(nameof(HasComponents));
        return vm;
    }

    public static PluginDetailViewModel FromStoreEntry(
        PluginStoreRowViewModel entry,
        PluginRowViewModel? installed)
    {
        var vm = new PluginDetailViewModel(
            id: entry.Id,
            name: entry.Name,
            displayName: entry.Label,
            version: string.IsNullOrWhiteSpace(entry.Version) ? (installed?.Version ?? "—") : entry.Version,
            marketplace: entry.Marketplace,
            sourceBadgeLabel: entry.SourceBadgeLabel,
            category: entry.Category,
            author: string.IsNullOrWhiteSpace(entry.Author) ? (installed?.Author ?? string.Empty) : entry.Author,
            homepage: string.IsNullOrWhiteSpace(entry.Homepage) ? (installed?.Homepage ?? string.Empty) : entry.Homepage,
            description: string.IsNullOrWhiteSpace(entry.Description) ? (installed?.Description ?? string.Empty) : entry.Description,
            tags: entry.Tags,
            isClientPlugin: entry.IsClientPlugin,
            clientPluginId: entry.ClientPluginId,
            hasConfiguration: entry.HasConfiguration,
            isInstalled: installed is not null || entry.IsInstalled,
            isEnabled: installed?.Enabled ?? entry.IsEnabled,
            isRestorableBuiltin: entry.IsRestorableBuiltin && installed is null,
            hasUnsupportedWebviewUi: entry.HasUnsupportedWebviewUi || (installed?.HasUnsupportedWebviewUi ?? false));

        if (installed is { RawComponents.Length: > 0 })
        {
            vm.ApplyComponentElements(installed.RawComponents);
        }

        return vm;
    }

    public void ApplyDescribeResult(PluginsDescribeResult result)
    {
        if (result.Metadata.ValueKind == JsonValueKind.Object)
        {
            if (TryReadString(result.Metadata, "version") is { } ver && (string.IsNullOrWhiteSpace(Version) || Version == "—"))
                Version = ver;
            if (TryReadString(result.Metadata, "author") is { } auth && string.IsNullOrWhiteSpace(Author))
                Author = auth;
            if (TryReadString(result.Metadata, "homepage") is { } home && string.IsNullOrWhiteSpace(Homepage))
                Homepage = home;
            if (TryReadString(result.Metadata, "description") is { } desc && string.IsNullOrWhiteSpace(Description))
                Description = desc;
        }

        if (PluginCompatibilityHelper.HasUnsupportedWebviewUi(result))
        {
            HasUnsupportedWebviewUi = true;
        }

        if (result.Components.Length > 0)
        {
            ApplyComponentElements(result.Components);
        }

        Diagnostics.Clear();
        if (result.Diagnostics is { Length: > 0 })
        {
            foreach (var diag in result.Diagnostics)
            {
                if (!string.IsNullOrWhiteSpace(diag.Message))
                {
                    Diagnostics.Add(diag.Message);
                }
            }
        }
        OnPropertyChanged(nameof(HasDiagnostics));
    }

    private void ApplyComponentElements(JsonElement[] elements)
    {
        var parsedGroups = new Dictionary<string, List<PluginComponentItemViewModel>>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in elements)
        {
            if (group.ValueKind != JsonValueKind.Object) continue;
            var kind = TryReadString(group, "kind") ?? TryReadString(group, "type") ?? "other";

            if (!parsedGroups.TryGetValue(kind, out var items))
            {
                items = [];
                parsedGroups[kind] = items;
            }

            if (group.TryGetProperty("items", out var itemsProp) && itemsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in itemsProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var text = item.GetString();
                        if (!string.IsNullOrWhiteSpace(text))
                            items.Add(new PluginComponentItemViewModel(text.Trim()));
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var itemName = TryReadString(item, "name") ?? TryReadString(item, "id") ?? TryReadString(item, "title");
                        if (!string.IsNullOrWhiteSpace(itemName))
                        {
                            items.Add(new PluginComponentItemViewModel(itemName, TryReadString(item, "description")));
                        }
                    }
                }
            }
            else if (TryReadString(group, "name") is { } singleName)
            {
                items.Add(new PluginComponentItemViewModel(singleName, TryReadString(group, "description")));
            }
        }

        string[] preferredOrder = ["skill", "mcp", "agent", "hook", "command", "ui", "webview"];
        Components.Clear();

        foreach (var kind in preferredOrder)
        {
            if (parsedGroups.Remove(kind, out var items) && items.Count > 0)
            {
                var isUi = PluginCompatibilityHelper.IsUiKind(kind);
                if (isUi) HasUnsupportedWebviewUi = true;
                Components.Add(new PluginComponentGroupViewModel(kind, FormatKindTitle(kind), items, isUi));
            }
        }

        foreach (var (kind, items) in parsedGroups)
        {
            if (items.Count == 0) continue;
            var isUi = PluginCompatibilityHelper.IsUiKind(kind);
            if (isUi) HasUnsupportedWebviewUi = true;
            Components.Add(new PluginComponentGroupViewModel(kind, FormatKindTitle(kind), items, isUi));
        }

        OnPropertyChanged(nameof(HasComponents));
    }

    private static string FormatKindTitle(string kind) => kind.Trim().ToLowerInvariant() switch
    {
        "skill" => "Skills（技能）",
        "mcp" => "MCP 服务器",
        "agent" => "Subagents（子代理）",
        "hook" => "Hooks（钩子）",
        "command" => "Commands（命令）",
        "ui" or "webview" or "ui_page" or "ui-page" or "uipage" or "uisurface" or "ui_surface"
            => "UI 页面（Webview — Avalonia 不加载）",
        _ => kind,
    };

    private static string? TryReadString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propertyName, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                var val = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
            }
        }
        return null;
    }
}
