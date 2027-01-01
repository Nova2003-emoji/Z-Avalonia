using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Domain.Preview;
using ZCode.Services.ClientPlugins;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Native client extension plugin management and inline configuration for
/// <c>zcode.client.autonomous-decision</c> (<c>POST /v1/decisions</c>).
/// </summary>
public sealed partial class PluginsViewModel
{
    private readonly List<PluginRowViewModel> _cliPlugins = [];
    private readonly List<PluginStoreRowViewModel> _cliAvailable = [];

    public ObservableCollection<string> RecentDecisionAudits { get; } = [];

    /// <summary>
    /// All first-party native Avalonia client extensions (both uninstalled and installed) so the
    /// user can discover, install, toggle, or configure them directly on the Plugins page without
    /// hunting inside the marketplace view.
    /// </summary>
    public ObservableCollection<PluginStoreRowViewModel> NativeClientExtensions { get; } = [];

    public bool HasNativeClientExtensions => NativeClientExtensions.Count > 0;

    public int InstalledNativeCount => NativeClientExtensions.Count(p => p.IsInstalled);

    public string NativeExtensionsSummary =>
        $"{InstalledNativeCount} / {NativeClientExtensions.Count}";

    [ObservableProperty]
    public partial bool IsDecisionConfigOpen { get; set; }

    [ObservableProperty]
    public partial string DecisionBaseUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DecisionModel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DecisionApiKeyInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DecisionApiKeyEnvVar { get; set; } = "ZCODE_DECISION_API_KEY";

    [ObservableProperty]
    public partial string DecisionAutoApproveThreshold { get; set; } = "0.85";

    [ObservableProperty]
    public partial string DecisionMaxRiskScore { get; set; } = "0.60";

    [ObservableProperty]
    public partial string DecisionDenyThreshold { get; set; } = "0.85";

    [ObservableProperty]
    public partial string DecisionTimeoutMs { get; set; } = "3000";

    [ObservableProperty]
    public partial string DecisionMaxConsecutiveDenies { get; set; } = "3";

    [ObservableProperty]
    public partial bool DecisionOnlyInAutonomousMode { get; set; } = true;

    [ObservableProperty]
    public partial string DecisionTrustedPrefixes { get; set; } = AutonomousDecisionConfig.Default.TrustedCommandPrefixes;

    [ObservableProperty]
    public partial string DecisionBlockedPatterns { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DecisionTestStatus { get; set; } = "尚未测试（填写 Base URL 与模型 ID 后点击「测试决策模型」）";

    [ObservableProperty]
    public partial bool IsTestingDecisionModel { get; set; }

    // ── Web Preview Studio inline configuration ─────────────────────────────────

    [ObservableProperty]
    public partial bool IsWebPreviewConfigOpen { get; set; }

    [ObservableProperty]
    public partial string WebPreviewEnginePreference { get; set; } = WebPreviewStudioConfig.EngineAuto;

    [ObservableProperty]
    public partial string WebPreviewIdleRecycleSeconds { get; set; } = "20";

    [ObservableProperty]
    public partial bool WebPreviewAllowCdnScripts { get; set; } = true;

    [ObservableProperty]
    public partial bool WebPreviewCaptureConsoleErrors { get; set; } = true;

    [ObservableProperty]
    public partial string WebPreviewDefaultDevServerUrl { get; set; } = WebPreviewStudioConfig.FallbackDevServerUrl;

    [ObservableProperty]
    public partial string WebPreviewConfigStatus { get; set; } = "修改后点击「保存配置」立即生效；停用或卸载扩展后自动恢复原版零注入模式。";

    public bool IsWebPreviewEngineAuto =>
        string.Equals(WebPreviewEnginePreference, WebPreviewStudioConfig.EngineAuto, StringComparison.Ordinal);

    public bool IsWebPreviewEngineNative =>
        string.Equals(WebPreviewEnginePreference, WebPreviewStudioConfig.EngineNativeWebView, StringComparison.Ordinal);

    public bool IsWebPreviewEngineExternal =>
        string.Equals(WebPreviewEnginePreference, WebPreviewStudioConfig.EngineExternalBrowser, StringComparison.Ordinal);

    partial void OnWebPreviewEnginePreferenceChanged(string value)
    {
        OnPropertyChanged(nameof(IsWebPreviewEngineAuto));
        OnPropertyChanged(nameof(IsWebPreviewEngineNative));
        OnPropertyChanged(nameof(IsWebPreviewEngineExternal));
    }

    public string DecisionApiKeyHint =>
        _clientPlugins?.HasStoredDecisionApiKey == true
            ? "已保存本地 API Key（留空保持不变，输入新值可覆盖）"
            : $"未保存本地 Key（可在此填写，或通过环境变量 {DecisionApiKeyEnvVar} 提供）";

    public bool HasRecentDecisionAudits => RecentDecisionAudits.Count > 0;

    partial void OnDecisionApiKeyEnvVarChanged(string value) =>
        OnPropertyChanged(nameof(DecisionApiKeyHint));

    private void InitializeClientPlugins()
    {
        if (_decisionGate is not null)
        {
            _decisionGate.AuditRecorded += OnDecisionAuditRecorded;
        }
        if (_clientPlugins is null) return;
        LoadDecisionConfigFields();
        LoadWebPreviewConfigFields();
        RefreshDecisionAudits();
        RebuildAllPluginLists();
        if (_plugins is null)
        {
            StatusText = $"{CountLabel}（客户端内置扩展已就绪）";
        }
    }

    private void OnDecisionAuditRecorded(DecisionAuditEntry entry)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var summary = entry.SummaryLine;
        _dispatcher.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            RecentDecisionAudits.Insert(0, summary);
            while (RecentDecisionAudits.Count > 20)
            {
                RecentDecisionAudits.RemoveAt(RecentDecisionAudits.Count - 1);
            }
            OnPropertyChanged(nameof(HasRecentDecisionAudits));
        });
    }

    private void RebuildAllPluginLists()
    {
        var selectedId = SelectedPlugin?.Id;
        Plugins.Clear();

        if (_clientPlugins is not null)
        {
            NativeClientExtensions.Clear();
            foreach (var desc in _clientPlugins.Catalog)
            {
                var state = _clientPlugins.GetState(desc.Id);
                NativeClientExtensions.Add(PluginStoreRowViewModel.FromClientPlugin(desc, state.Installed, state.Enabled));
                if (!state.Installed) continue;
                Plugins.Add(PluginRowViewModel.FromClientPlugin(desc, state.Enabled));
            }
            OnPropertyChanged(nameof(HasNativeClientExtensions));
            OnPropertyChanged(nameof(InstalledNativeCount));
            OnPropertyChanged(nameof(NativeExtensionsSummary));
        }

        foreach (var cli in _cliPlugins)
        {
            Plugins.Add(cli);
        }

        SelectedPlugin = Plugins.FirstOrDefault(p => p.Id == selectedId) ?? Plugins.FirstOrDefault();

        var installedCliById = _cliPlugins.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        Available.Clear();
        var availableSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_clientPlugins is not null)
        {
            foreach (var desc in _clientPlugins.Catalog)
            {
                if (_clientPlugins.IsInstalled(desc.Id)) continue;
                var row = PluginStoreRowViewModel.FromClientPlugin(desc, isInstalled: false, isEnabled: false);
                Available.Add(row);
                availableSeen.Add(row.Id);
            }
        }

        foreach (var cli in _cliAvailable)
        {
            if (availableSeen.Add(cli.Id))
            {
                Available.Add(cli);
            }
        }

        foreach (var cdn in _cdnOfficialEntries)
        {
            if (!installedCliById.ContainsKey(cdn.Id) && availableSeen.Add(cdn.Id))
            {
                Available.Add(cdn);
            }
        }

        RestorableBuiltins.Clear();
        foreach (var builtin in _cliRestorableBuiltins)
        {
            RestorableBuiltins.Add(builtin);
        }

        SelectedAvailable = Available.FirstOrDefault();
        RebuildPluginGroups();
        RebuildUnifiedMarketplaceCatalog(installedCliById);
        RefreshSelectedDetailLiveState();
        OnPropertyChanged(nameof(CountLabel));
    }

    [RelayCommand]
    public void OpenConfigurePlugin(PluginRowViewModel? plugin)
    {
        if (plugin is null || !plugin.IsClientPlugin || !plugin.HasConfiguration) return;
        if (string.Equals(plugin.Id, ClientPluginIds.AutonomousDecision, StringComparison.Ordinal))
        {
            LoadDecisionConfigFields();
            RefreshDecisionAudits();
            IsDecisionConfigOpen = !IsDecisionConfigOpen;
        }
        else if (string.Equals(plugin.Id, ClientPluginIds.WebPreviewStudio, StringComparison.Ordinal))
        {
            LoadWebPreviewConfigFields();
            IsWebPreviewConfigOpen = !IsWebPreviewConfigOpen;
        }
    }

    [RelayCommand]
    public void OpenConfigureNativeExtension(PluginStoreRowViewModel? entry)
    {
        if (entry is null || !entry.IsClientPlugin || !entry.HasConfiguration) return;
        var id = entry.ClientPluginId ?? entry.Id;
        if (string.Equals(id, ClientPluginIds.AutonomousDecision, StringComparison.Ordinal))
        {
            LoadDecisionConfigFields();
            RefreshDecisionAudits();
            IsDecisionConfigOpen = !IsDecisionConfigOpen;
        }
        else if (string.Equals(id, ClientPluginIds.WebPreviewStudio, StringComparison.Ordinal))
        {
            LoadWebPreviewConfigFields();
            IsWebPreviewConfigOpen = !IsWebPreviewConfigOpen;
        }
    }

    [RelayCommand]
    public void ToggleNativeExtensionEnabled(PluginStoreRowViewModel? entry)
    {
        if (_clientPlugins is null || entry is null || !entry.IsClientPlugin) return;
        var id = entry.ClientPluginId ?? entry.Id;
        var next = !_clientPlugins.IsEnabled(id);
        _clientPlugins.SetEnabled(id, next);
        StatusText = next ? $"已启用原生扩展 {entry.Label}" : $"已停用原生扩展 {entry.Label}";
        RebuildAllPluginLists();
    }

    [RelayCommand]
    public void UninstallNativeExtension(PluginStoreRowViewModel? entry)
    {
        if (_clientPlugins is null || entry is null || !entry.IsClientPlugin) return;
        var id = entry.ClientPluginId ?? entry.Id;
        _clientPlugins.Uninstall(id);
        if (string.Equals(id, ClientPluginIds.AutonomousDecision, StringComparison.Ordinal))
        {
            IsDecisionConfigOpen = false;
        }
        else if (string.Equals(id, ClientPluginIds.WebPreviewStudio, StringComparison.Ordinal))
        {
            IsWebPreviewConfigOpen = false;
        }
        StatusText = $"已卸载原生扩展 {entry.Label}（已恢复原版逻辑）";
        RebuildAllPluginLists();
    }

    [RelayCommand]
    public void CloseDecisionConfig() => IsDecisionConfigOpen = false;

    [RelayCommand]
    public void CloseWebPreviewConfig() => IsWebPreviewConfigOpen = false;

    [RelayCommand]
    public void SelectWebPreviewEngine(string? preference)
    {
        WebPreviewEnginePreference = WebPreviewStudioConfig.NormalizeEnginePreference(preference);
    }

    [RelayCommand]
    public void SaveWebPreviewConfig()
    {
        if (_clientPlugins is null) return;
        var rawUrl = string.IsNullOrWhiteSpace(WebPreviewDefaultDevServerUrl)
            ? WebPreviewStudioConfig.FallbackDevServerUrl
            : WebPreviewDefaultDevServerUrl.Trim();
        if (!HtmlPreviewSecurity.TryValidateLoopbackDevServerUrl(rawUrl, out var normalizedUri, out var urlError)
            || normalizedUri is null)
        {
            WebPreviewConfigStatus = urlError ?? "默认 Dev Server URL 必须是本地回环地址（localhost / 127.0.0.1 / [::1]）。";
            StatusText = "保存失败：" + WebPreviewConfigStatus;
            return;
        }

        var config = new WebPreviewStudioConfig
        {
            EnginePreference = WebPreviewStudioConfig.NormalizeEnginePreference(WebPreviewEnginePreference),
            IdleRecycleSeconds = ParseIntOr(
                WebPreviewIdleRecycleSeconds,
                WebPreviewStudioConfig.Default.IdleRecycleSeconds,
                WebPreviewStudioConfig.MinIdleRecycleSeconds,
                WebPreviewStudioConfig.MaxIdleRecycleSeconds),
            AllowCdnScripts = WebPreviewAllowCdnScripts,
            CaptureConsoleErrors = WebPreviewCaptureConsoleErrors,
            DefaultDevServerUrl = normalizedUri.AbsoluteUri.TrimEnd('/'),
        };

        if (!_clientPlugins.SaveWebPreviewStudioConfig(config, out var error))
        {
            StatusText = "保存失败：" + (error ?? "本地配置目录不可写");
            WebPreviewConfigStatus = "配置未保存（本地存储不可写），请检查 ~/.zcode 目录权限后重试。";
            return;
        }

        LoadWebPreviewConfigFields();
        StatusText = "已保存「Web 预览增强」配置";
        WebPreviewConfigStatus = "配置已保存并实时生效。";
    }

    private void LoadWebPreviewConfigFields()
    {
        if (_clientPlugins is null) return;
        var cfg = _clientPlugins.GetWebPreviewStudioConfig();
        WebPreviewEnginePreference = cfg.EnginePreference;
        WebPreviewIdleRecycleSeconds = cfg.IdleRecycleSeconds.ToString(CultureInfo.InvariantCulture);
        WebPreviewAllowCdnScripts = cfg.AllowCdnScripts;
        WebPreviewCaptureConsoleErrors = cfg.CaptureConsoleErrors;
        WebPreviewDefaultDevServerUrl = cfg.DefaultDevServerUrl;
    }

    [RelayCommand]
    public void SaveDecisionConfig()
    {
        if (_clientPlugins is null) return;
        var config = BuildDecisionConfigFromFields();
        var keyUpdate = string.IsNullOrWhiteSpace(DecisionApiKeyInput) ? null : DecisionApiKeyInput.Trim();
        if (!_clientPlugins.SaveDecisionConfig(config, keyUpdate, clearStoredApiKey: false, out var error))
        {
            StatusText = "保存失败：" + (error ?? "本地配置目录不可写");
            DecisionTestStatus = "配置未保存（本地存储不可写），请检查 ~/.zcode 目录权限后重试。";
            return;
        }
        DecisionApiKeyInput = string.Empty;
        LoadDecisionConfigFields();
        OnPropertyChanged(nameof(DecisionApiKeyHint));
        StatusText = "已保存「自主模式决策门控」配置";
        DecisionTestStatus = "配置已保存，可点击「测试决策模型」验证真实返回。";
    }

    [RelayCommand]
    public void ClearDecisionApiKey()
    {
        if (_clientPlugins is null) return;
        if (!_clientPlugins.SaveDecisionConfig(BuildDecisionConfigFromFields(), apiKeyUpdate: null,
                clearStoredApiKey: true, out var error))
        {
            StatusText = "清除失败：" + (error ?? "本地配置目录不可写");
            DecisionTestStatus = "API Key 未能清除（本地存储不可写）。";
            return;
        }
        DecisionApiKeyInput = string.Empty;
        OnPropertyChanged(nameof(DecisionApiKeyHint));
        DecisionTestStatus = "已清除本地保存的 API Key。";
    }

    [RelayCommand]
    public async Task TestDecisionModelAsync(CancellationToken ct = default)
    {
        if (_decisionGate is null || IsTestingDecisionModel) return;
        IsTestingDecisionModel = true;
        DecisionTestStatus = "正在向 /v1/decisions 发送安全演练请求…";
        try
        {
            var cfg = BuildDecisionConfigFromFields();
            var keyOverride = string.IsNullOrWhiteSpace(DecisionApiKeyInput) ? null : DecisionApiKeyInput.Trim();
            var result = await _decisionGate.TestConnectionAsync(cfg, keyOverride, ct).ConfigureAwait(true);
            if (result.Succeeded)
            {
                var risk = result.RiskScore.HasValue ? $"{result.RiskScore.Value:0.00}/3" : "—";
                var model = string.IsNullOrWhiteSpace(result.ResolvedModel) ? cfg.Model : result.ResolvedModel;
                DecisionTestStatus =
                    $"连通成功 ({result.LatencyMs}ms · {model}) → verdict={result.Verdict} (prob={result.VerdictProbability:0.00}, risk={risk})";
            }
            else
            {
                DecisionTestStatus = $"测试失败 ({result.LatencyMs}ms)：{result.ErrorMessage}";
            }
        }
        catch (Exception ex)
        {
            DecisionTestStatus = "测试异常：" + ex.Message;
        }
        finally
        {
            IsTestingDecisionModel = false;
        }
    }

    public void RefreshDecisionAudits()
    {
        RecentDecisionAudits.Clear();
        if (_decisionGate is not null)
        {
            foreach (var entry in _decisionGate.GetRecentAudits())
            {
                RecentDecisionAudits.Add(entry.SummaryLine);
            }
        }
        OnPropertyChanged(nameof(HasRecentDecisionAudits));
    }

    private void LoadDecisionConfigFields()
    {
        if (_clientPlugins is null) return;
        var cfg = _clientPlugins.GetDecisionConfig();
        DecisionBaseUrl = cfg.BaseUrl;
        DecisionModel = cfg.Model;
        DecisionApiKeyEnvVar = cfg.ApiKeyEnvVar;
        DecisionAutoApproveThreshold = cfg.AutoApproveMinProbability.ToString("0.00", CultureInfo.InvariantCulture);
        DecisionMaxRiskScore = cfg.MaxAutoApproveRiskScore.ToString("0.00", CultureInfo.InvariantCulture);
        DecisionDenyThreshold = cfg.DenyMinProbability.ToString("0.00", CultureInfo.InvariantCulture);
        DecisionTimeoutMs = cfg.TimeoutMs.ToString(CultureInfo.InvariantCulture);
        DecisionMaxConsecutiveDenies = cfg.MaxConsecutiveDenies.ToString(CultureInfo.InvariantCulture);
        DecisionOnlyInAutonomousMode = cfg.ApplyOnlyInAutonomousMode;
        DecisionTrustedPrefixes = cfg.TrustedCommandPrefixes;
        DecisionBlockedPatterns = cfg.BlockedPatterns;
        OnPropertyChanged(nameof(DecisionApiKeyHint));
    }

    private AutonomousDecisionConfig BuildDecisionConfigFromFields() => new()
    {
        BaseUrl = (DecisionBaseUrl ?? string.Empty).Trim(),
        Model = (DecisionModel ?? string.Empty).Trim(),
        ApiKeyEnvVar = string.IsNullOrWhiteSpace(DecisionApiKeyEnvVar)
            ? AutonomousDecisionConfig.Default.ApiKeyEnvVar
            : DecisionApiKeyEnvVar.Trim(),
        AutoApproveMinProbability = ParseDoubleOr(DecisionAutoApproveThreshold, 0.85, 0.5, 0.99),
        MaxAutoApproveRiskScore = ParseDoubleOr(DecisionMaxRiskScore, 0.60, 0.0, 3.0),
        DenyMinProbability = ParseDoubleOr(DecisionDenyThreshold, 0.85, 0.5, 0.99),
        TimeoutMs = ParseIntOr(DecisionTimeoutMs, 3000, 500, 15000),
        MaxConsecutiveDenies = ParseIntOr(DecisionMaxConsecutiveDenies, 3, 1, 10),
        ApplyOnlyInAutonomousMode = DecisionOnlyInAutonomousMode,
        TrustedCommandPrefixes = DecisionTrustedPrefixes ?? string.Empty,
        BlockedPatterns = DecisionBlockedPatterns ?? string.Empty,
    };

    private static double ParseDoubleOr(string? text, double fallback, double min, double max) =>
        double.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            && !double.IsNaN(v) && !double.IsInfinity(v)
            ? Math.Clamp(v, min, max)
            : fallback;

    private static int ParseIntOr(string? text, int fallback, int min, int max) =>
        int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? Math.Clamp(v, min, max)
            : fallback;
}
