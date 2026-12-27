using System.Globalization;
using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;

namespace ZCode.Services.ClientPlugins;

/// <summary>
/// Manages first-party Avalonia client extension plugins (install, uninstall, enable/disable,
/// non-secret options, and separate local secret storage).
/// <para>
/// Persistence is atomic (<c>write temp → rename</c>) and NativeAOT-safe via
/// <see cref="ZCodeJsonContext"/>. When a plugin is uninstalled or disabled, the client reverts
/// cleanly to vanilla behavior with zero background work.
/// </para>
/// </summary>
public sealed class ClientPluginRegistry
{
    public const string DecisionApiKeySecretName = "zcode.client.autonomous-decision:apiKey";

    public static IReadOnlyList<ClientPluginDescriptor> BuiltInCatalog { get; } =
    [
        new(
            Id: ClientPluginIds.SystemMonitor,
            Name: "系统资源监控",
            Version: "1.0.0",
            Category: "工作台监控",
            Description: "在顶栏实时显示整机 / ZCode 应用的 CPU、内存、存储、网络与温度胶囊；停用或卸载后自动停止采样并恢复原版极简顶栏。",
            HasConfiguration: false,
            DefaultInstalled: true,
            DefaultEnabled: true),
        new(
            Id: ClientPluginIds.ContextInsights,
            Name: "上下文洞察",
            Version: "1.0.0",
            Category: "统计与洞察",
            Description: "在左侧栏与命令面板提供 Token 用量、模型分布、会话成本与按日趋势洞察页；停用或卸载后隐藏入口恢复原版侧栏。",
            HasConfiguration: false,
            DefaultInstalled: true,
            DefaultEnabled: true),
        new(
            Id: ClientPluginIds.AutonomousDecision,
            Name: "自主模式决策门控",
            Version: "1.0.0",
            Category: "安全与自动化",
            Description: "在自主模式下通过「硬规则 + 标准 /v1/decisions 决策模型 + 熔断兜底」自动放行安全本地操作、拦截高危越权并回退灰区人工确认；未安装时完全使用原版审批逻辑。",
            HasConfiguration: true,
            DefaultInstalled: false,
            DefaultEnabled: false),
    ];

    private readonly object _gate = new();
    private readonly string _storePath;
    private readonly string _secretsPath;
    private readonly Dictionary<string, ClientPluginEntryState> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);

    public ClientPluginRegistry(string? storePath = null, string? secretsPath = null)
    {
        _storePath = string.IsNullOrWhiteSpace(storePath) ? DefaultStorePath() : storePath;
        _secretsPath = string.IsNullOrWhiteSpace(secretsPath)
            ? DeriveSecretsPath(_storePath)
            : secretsPath;
        Load();
    }

    public string StorePath => _storePath;

    public string SecretsPath => _secretsPath;

    public IReadOnlyList<ClientPluginDescriptor> Catalog => BuiltInCatalog;

    /// <summary>Raised with the changed plugin ID whenever install/enable/config state changes.</summary>
    public event Action<string>? PluginStateChanged;

    public static string DefaultStorePath()
    {
        var home = Environment.GetEnvironmentVariable("ZCODE_HOME");
        if (string.IsNullOrWhiteSpace(home))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            home = Path.Combine(string.IsNullOrEmpty(profile) ? "." : profile, ".zcode");
        }

        return Path.Combine(home, "avalonia-plugins.json");
    }

    private static string DeriveSecretsPath(string storePath)
    {
        var dir = Path.GetDirectoryName(storePath) ?? ".";
        var name = Path.GetFileNameWithoutExtension(storePath);
        return Path.Combine(dir, $"{name}.secrets.json");
    }

    public static ClientPluginDescriptor? FindDescriptor(string? pluginId) =>
        string.IsNullOrWhiteSpace(pluginId)
            ? null
            : BuiltInCatalog.FirstOrDefault(d => string.Equals(d.Id, pluginId, StringComparison.Ordinal));

    public ClientPluginEntryState GetState(string pluginId)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(pluginId, out var state)) return state;
            var desc = FindDescriptor(pluginId);
            return desc is null
                ? new ClientPluginEntryState()
                : new ClientPluginEntryState { Installed = desc.DefaultInstalled, Enabled = desc.DefaultEnabled };
        }
    }

    public bool IsInstalled(string pluginId) => GetState(pluginId).Installed;

    public bool IsEnabled(string pluginId)
    {
        var state = GetState(pluginId);
        return state.Installed && state.Enabled;
    }

    public bool IsActive(string pluginId) => IsEnabled(pluginId);

    public void Install(string pluginId)
    {
        if (FindDescriptor(pluginId) is null) return;
        lock (_gate)
        {
            var prev = GetStateLocked(pluginId);
            _entries[pluginId] = prev with { Installed = true, Enabled = true };
            SaveStoreLocked();
        }
        PluginStateChanged?.Invoke(pluginId);
    }

    public void Uninstall(string pluginId)
    {
        if (FindDescriptor(pluginId) is null) return;
        lock (_gate)
        {
            var prev = GetStateLocked(pluginId);
            _entries[pluginId] = prev with { Installed = false, Enabled = false };
            SaveStoreLocked();
        }
        PluginStateChanged?.Invoke(pluginId);
    }

    public void SetEnabled(string pluginId, bool enabled)
    {
        if (FindDescriptor(pluginId) is null) return;
        lock (_gate)
        {
            var prev = GetStateLocked(pluginId);
            if (!prev.Installed && !enabled) return;
            _entries[pluginId] = prev with { Installed = true, Enabled = enabled };
            SaveStoreLocked();
        }
        PluginStateChanged?.Invoke(pluginId);
    }

    public AutonomousDecisionConfig GetDecisionConfig()
    {
        lock (_gate)
        {
            var opts = GetStateLocked(ClientPluginIds.AutonomousDecision).Options;
            var def = AutonomousDecisionConfig.Default;
            if (opts is null || opts.Count == 0) return def;

            return new AutonomousDecisionConfig
            {
                BaseUrl = ReadStr(opts, "baseUrl", def.BaseUrl),
                Model = ReadStr(opts, "model", def.Model),
                ApiKeyEnvVar = ReadStr(opts, "apiKeyEnvVar", def.ApiKeyEnvVar),
                AutoApproveMinProbability = ClampDouble(ReadDouble(opts, "autoApproveMinProbability", def.AutoApproveMinProbability), 0.5, 0.99),
                MaxAutoApproveRiskScore = ClampDouble(ReadDouble(opts, "maxAutoApproveRiskScore", def.MaxAutoApproveRiskScore), 0.0, 3.0),
                DenyMinProbability = ClampDouble(ReadDouble(opts, "denyMinProbability", def.DenyMinProbability), 0.5, 0.99),
                TimeoutMs = Math.Clamp(ReadInt(opts, "timeoutMs", def.TimeoutMs), 500, 15000),
                MaxConsecutiveDenies = Math.Clamp(ReadInt(opts, "maxConsecutiveDenies", def.MaxConsecutiveDenies), 1, 10),
                ApplyOnlyInAutonomousMode = ReadBool(opts, "applyOnlyInAutonomousMode", def.ApplyOnlyInAutonomousMode),
                TrustedCommandPrefixes = ReadStr(opts, "trustedCommandPrefixes", def.TrustedCommandPrefixes),
                BlockedPatterns = ReadStr(opts, "blockedPatterns", def.BlockedPatterns),
            };
        }
    }

    public bool HasStoredDecisionApiKey
    {
        get
        {
            lock (_gate)
            {
                return _secrets.TryGetValue(DecisionApiKeySecretName, out var v) && !string.IsNullOrWhiteSpace(v);
            }
        }
    }

    /// <summary>
    /// Resolves the decision API key from local secret store first, then from the configured
    /// environment variable (default <c>ZCODE_DECISION_API_KEY</c>).
    /// </summary>
    public string? ResolveDecisionApiKey(AutonomousDecisionConfig? config = null)
    {
        lock (_gate)
        {
            if (_secrets.TryGetValue(DecisionApiKeySecretName, out var stored) && !string.IsNullOrWhiteSpace(stored))
            {
                return stored.Trim();
            }
        }

        var envName = (config ?? GetDecisionConfig()).ApiKeyEnvVar?.Trim();
        if (!string.IsNullOrWhiteSpace(envName))
        {
            var envVal = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(envVal)) return envVal.Trim();
        }

        return null;
    }

    public void SaveDecisionConfig(AutonomousDecisionConfig config, string? apiKeyUpdate = null, bool clearStoredApiKey = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_gate)
        {
            var prev = GetStateLocked(ClientPluginIds.AutonomousDecision);
            var opts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["baseUrl"] = (config.BaseUrl ?? string.Empty).Trim(),
                ["model"] = (config.Model ?? string.Empty).Trim(),
                ["apiKeyEnvVar"] = string.IsNullOrWhiteSpace(config.ApiKeyEnvVar)
                    ? AutonomousDecisionConfig.Default.ApiKeyEnvVar
                    : config.ApiKeyEnvVar.Trim(),
                ["autoApproveMinProbability"] = ClampDouble(config.AutoApproveMinProbability, 0.5, 0.99).ToString("0.00", CultureInfo.InvariantCulture),
                ["maxAutoApproveRiskScore"] = ClampDouble(config.MaxAutoApproveRiskScore, 0.0, 3.0).ToString("0.00", CultureInfo.InvariantCulture),
                ["denyMinProbability"] = ClampDouble(config.DenyMinProbability, 0.5, 0.99).ToString("0.00", CultureInfo.InvariantCulture),
                ["timeoutMs"] = Math.Clamp(config.TimeoutMs, 500, 15000).ToString(CultureInfo.InvariantCulture),
                ["maxConsecutiveDenies"] = Math.Clamp(config.MaxConsecutiveDenies, 1, 10).ToString(CultureInfo.InvariantCulture),
                ["applyOnlyInAutonomousMode"] = config.ApplyOnlyInAutonomousMode ? "true" : "false",
                ["trustedCommandPrefixes"] = config.TrustedCommandPrefixes ?? string.Empty,
                ["blockedPatterns"] = config.BlockedPatterns ?? string.Empty,
            };
            _entries[ClientPluginIds.AutonomousDecision] = prev with { Options = opts };
            SaveStoreLocked();

            if (clearStoredApiKey)
            {
                if (_secrets.Remove(DecisionApiKeySecretName)) SaveSecretsLocked();
            }
            else if (!string.IsNullOrWhiteSpace(apiKeyUpdate))
            {
                _secrets[DecisionApiKeySecretName] = apiKeyUpdate.Trim();
                SaveSecretsLocked();
            }
        }

        PluginStateChanged?.Invoke(ClientPluginIds.AutonomousDecision);
    }

    private ClientPluginEntryState GetStateLocked(string pluginId)
    {
        if (_entries.TryGetValue(pluginId, out var state)) return state;
        var desc = FindDescriptor(pluginId);
        return desc is null
            ? new ClientPluginEntryState()
            : new ClientPluginEntryState { Installed = desc.DefaultInstalled, Enabled = desc.DefaultEnabled };
    }

    private void Load()
    {
        lock (_gate)
        {
            _entries.Clear();
            foreach (var desc in BuiltInCatalog)
            {
                _entries[desc.Id] = new ClientPluginEntryState
                {
                    Installed = desc.DefaultInstalled,
                    Enabled = desc.DefaultEnabled,
                };
            }

            try
            {
                if (File.Exists(_storePath))
                {
                    var text = File.ReadAllText(_storePath);
                    var dto = JsonSerializer.Deserialize(text, ZCodeJson.Info<ClientPluginStoreState>());
                    if (dto?.Plugins is not null)
                    {
                        foreach (var (id, entry) in dto.Plugins)
                        {
                            if (FindDescriptor(id) is not null && entry is not null)
                            {
                                _entries[id] = entry with { Enabled = entry.Installed && entry.Enabled };
                            }
                        }
                    }
                }
            }
            catch
            {
                // Corrupt or unreadable local plugin file falls back cleanly to catalog defaults.
            }

            _secrets.Clear();
            try
            {
                if (File.Exists(_secretsPath))
                {
                    var text = File.ReadAllText(_secretsPath);
                    var dto = JsonSerializer.Deserialize(text, ZCodeJson.Info<ClientPluginSecretsState>());
                    if (dto?.Secrets is not null)
                    {
                        foreach (var (k, v) in dto.Secrets)
                        {
                            if (!string.IsNullOrEmpty(k) && !string.IsNullOrWhiteSpace(v))
                            {
                                _secrets[k] = v;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Ignore corrupt local secrets file.
            }
        }
    }

    private void SaveStoreLocked()
    {
        var dto = new ClientPluginStoreState
        {
            Version = 1,
            Plugins = new Dictionary<string, ClientPluginEntryState>(_entries, StringComparer.Ordinal),
        };
        WriteAtomicJson(_storePath, JsonSerializer.Serialize(dto, ZCodeJson.Info<ClientPluginStoreState>()), restrictedPermissions: false);
    }

    private void SaveSecretsLocked()
    {
        var dto = new ClientPluginSecretsState
        {
            Version = 1,
            Secrets = new Dictionary<string, string>(_secrets, StringComparer.Ordinal),
        };
        WriteAtomicJson(_secretsPath, JsonSerializer.Serialize(dto, ZCodeJson.Info<ClientPluginSecretsState>()), restrictedPermissions: true);
    }

    private static void WriteAtomicJson(string path, string json, bool restrictedPermissions)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, json);
            if (restrictedPermissions && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            // Never crash the UI when local profile storage is temporarily read-only.
        }
    }

    private static string ReadStr(Dictionary<string, string> opts, string key, string fallback) =>
        opts.TryGetValue(key, out var v) ? v : fallback;

    private static double ReadDouble(Dictionary<string, string> opts, string key, double fallback) =>
        opts.TryGetValue(key, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static int ReadInt(Dictionary<string, string> opts, string key, int fallback) =>
        opts.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static bool ReadBool(Dictionary<string, string> opts, string key, bool fallback) =>
        opts.TryGetValue(key, out var v) && bool.TryParse(v, out var parsed) ? parsed : fallback;

    private static double ClampDouble(double v, double min, double max) =>
        double.IsNaN(v) || double.IsInfinity(v) ? min : Math.Clamp(v, min, max);
}
