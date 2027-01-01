using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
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
            Description: "顶栏实时 CPU、内存、存储、网络与温度监控",
            HasConfiguration: false,
            DefaultInstalled: false,
            DefaultEnabled: false),
        new(
            Id: ClientPluginIds.ContextInsights,
            Name: "上下文洞察",
            Version: "1.0.0",
            Category: "统计与洞察",
            Description: "Token 用量、模型分布与按日趋势洞察",
            HasConfiguration: false,
            DefaultInstalled: false,
            DefaultEnabled: false),
        new(
            Id: ClientPluginIds.AutonomousDecision,
            Name: "自主模式决策门控",
            Version: "1.0.0",
            Category: "安全与自动化",
            Description: "基于 /v1/decisions 模型的自主模式自动审批与高危拦截",
            HasConfiguration: true,
            DefaultInstalled: false,
            DefaultEnabled: false),
        new(
            Id: ClientPluginIds.WebPreviewStudio,
            Name: "Web 预览增强",
            Version: "1.0.0",
            Category: "预览与调试",
            Description: "控制台报错一键发给 Agent 修复 + 本地 Dev Server 实时预览面板",
            HasConfiguration: true,
            DefaultInstalled: false,
            DefaultEnabled: false),
    ];

    private readonly Lock _gate = new();
    private readonly string _storePath;
    private readonly string _secretsPath;
    private readonly Dictionary<string, ClientPluginEntryState> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _optedOutMarketplaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);

    /// <summary>
    /// Raw <c>dpapi:</c> blobs that could not be decrypted on this machine/user (roamed profile,
    /// different Windows account, …). They are never exposed as secrets, but they are written back
    /// verbatim so saving an unrelated secret never silently destroys them.
    /// </summary>
    private readonly Dictionary<string, string> _unreadableSecrets = new(StringComparer.Ordinal);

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

    public bool IsMarketplaceOptedOut(string? marketplaceId)
    {
        if (string.IsNullOrWhiteSpace(marketplaceId)) return false;
        lock (_gate) return _optedOutMarketplaces.Contains(marketplaceId.Trim());
    }

    public void SetMarketplaceOptedOut(string? marketplaceId, bool optedOut)
    {
        if (string.IsNullOrWhiteSpace(marketplaceId)) return;
        var id = marketplaceId.Trim();
        lock (_gate)
        {
            var changed = optedOut
                ? _optedOutMarketplaces.Add(id)
                : _optedOutMarketplaces.Remove(id);
            if (!changed) return;
            TrySaveStoreLocked(out _);
        }
    }

    public void Install(string pluginId)
    {
        if (FindDescriptor(pluginId) is null) return;
        lock (_gate)
        {
            var prev = GetStateLocked(pluginId);
            _entries[pluginId] = prev with { Installed = true, Enabled = true };
            TrySaveStoreLocked(out _);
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
            TrySaveStoreLocked(out _);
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
            TrySaveStoreLocked(out _);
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

    /// <summary>
    /// Persist the decision gate config (and optionally the API key). Returns <c>false</c> and sets
    /// <paramref name="error"/> when the local profile store cannot be written, so the UI never
    /// claims a save that silently did not happen.
    /// </summary>
    public bool SaveDecisionConfig(AutonomousDecisionConfig config, string? apiKeyUpdate,
        bool clearStoredApiKey, out string? error)
    {
        ArgumentNullException.ThrowIfNull(config);
        error = null;
        bool changed;
        lock (_gate)
        {
            changed = SaveDecisionConfigLocked(config, apiKeyUpdate, clearStoredApiKey, out error);
        }

        if (changed)
        {
            // Never raise user-visible events while holding the store lock.
            PluginStateChanged?.Invoke(ClientPluginIds.AutonomousDecision);
        }

        return changed;
    }

    private bool SaveDecisionConfigLocked(AutonomousDecisionConfig config, string? apiKeyUpdate,
        bool clearStoredApiKey, out string? error)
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

        // 1) Secrets FIRST: the at-rest key material must land before the (non-secret) config
        //    store claims success, otherwise a crash between the two files leaves a "saved"
        //    config pointing at a key that never reached the disk.
        var mutatesSecrets = clearStoredApiKey || !string.IsNullOrWhiteSpace(apiKeyUpdate);
        _secrets.TryGetValue(DecisionApiKeySecretName, out var previousSecret);
        var previousUnreadable = _unreadableSecrets.TryGetValue(DecisionApiKeySecretName, out var staleBlob)
            ? staleBlob
            : null;

        if (mutatesSecrets)
        {
            if (clearStoredApiKey)
            {
                _secrets.Remove(DecisionApiKeySecretName);
                // Explicit removal also discards a stale cross-machine blob for this key.
                _unreadableSecrets.Remove(DecisionApiKeySecretName);
            }
            else
            {
                _secrets[DecisionApiKeySecretName] = apiKeyUpdate!.Trim();
                _unreadableSecrets.Remove(DecisionApiKeySecretName);
            }

            if (!TrySaveSecretsLocked(out error))
            {
                RestoreSecretLocked(previousSecret, previousUnreadable);
                _entries[ClientPluginIds.AutonomousDecision] = prev;
                return false;
            }
        }

        // 2) Only then persist the public store.
        if (!TrySaveStoreLocked(out error))
        {
            _entries[ClientPluginIds.AutonomousDecision] = prev;
            if (mutatesSecrets)
            {
                RestoreSecretLocked(previousSecret, previousUnreadable);
                // Rewrite the secrets file so disk and memory agree again (best effort: a second
                // failure here is still reported as the original error, and the key is intact).
                TrySaveSecretsLocked(out _);
            }

            return false;
        }

        return true;
    }

    private void RestoreSecretLocked(string? previousSecret, string? previousUnreadable)
    {
        if (previousSecret is null) _secrets.Remove(DecisionApiKeySecretName);
        else _secrets[DecisionApiKeySecretName] = previousSecret;

        if (previousUnreadable is null) _unreadableSecrets.Remove(DecisionApiKeySecretName);
        else _unreadableSecrets[DecisionApiKeySecretName] = previousUnreadable;
    }

    /// <summary>Kept for callers that only need the "did it work" bit.</summary>
    public bool SaveDecisionConfig(AutonomousDecisionConfig config, string? apiKeyUpdate = null,
        bool clearStoredApiKey = false) =>
        SaveDecisionConfig(config, apiKeyUpdate, clearStoredApiKey, out _);

    public WebPreviewStudioConfig GetWebPreviewStudioConfig()
    {
        lock (_gate)
        {
            var opts = GetStateLocked(ClientPluginIds.WebPreviewStudio).Options;
            var def = WebPreviewStudioConfig.Default;
            if (opts is null || opts.Count == 0) return def;

            var rawUrl = ReadStr(opts, "defaultDevServerUrl", def.DefaultDevServerUrl);
            return new WebPreviewStudioConfig
            {
                EnginePreference = WebPreviewStudioConfig.NormalizeEnginePreference(
                    ReadStr(opts, "enginePreference", def.EnginePreference)),
                IdleRecycleSeconds = WebPreviewStudioConfig.ClampIdleRecycleSeconds(
                    ReadInt(opts, "idleRecycleSeconds", def.IdleRecycleSeconds)),
                AllowCdnScripts = ReadBool(opts, "allowCdnScripts", def.AllowCdnScripts),
                CaptureConsoleErrors = ReadBool(opts, "captureConsoleErrors", def.CaptureConsoleErrors),
                DefaultDevServerUrl = string.IsNullOrWhiteSpace(rawUrl)
                    ? WebPreviewStudioConfig.FallbackDevServerUrl
                    : rawUrl.Trim(),
            };
        }
    }

    public bool SaveWebPreviewStudioConfig(WebPreviewStudioConfig config, out string? error)
    {
        ArgumentNullException.ThrowIfNull(config);
        error = null;
        bool saved;
        lock (_gate)
        {
            var prev = GetStateLocked(ClientPluginIds.WebPreviewStudio);
            var url = string.IsNullOrWhiteSpace(config.DefaultDevServerUrl)
                ? WebPreviewStudioConfig.FallbackDevServerUrl
                : config.DefaultDevServerUrl.Trim();
            var opts = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["enginePreference"] = WebPreviewStudioConfig.NormalizeEnginePreference(config.EnginePreference),
                ["idleRecycleSeconds"] = WebPreviewStudioConfig.ClampIdleRecycleSeconds(config.IdleRecycleSeconds)
                    .ToString(CultureInfo.InvariantCulture),
                ["allowCdnScripts"] = config.AllowCdnScripts ? "true" : "false",
                ["captureConsoleErrors"] = config.CaptureConsoleErrors ? "true" : "false",
                ["defaultDevServerUrl"] = url,
            };
            _entries[ClientPluginIds.WebPreviewStudio] = prev with { Options = opts };
            if (!TrySaveStoreLocked(out error))
            {
                _entries[ClientPluginIds.WebPreviewStudio] = prev;
                saved = false;
            }
            else
            {
                saved = true;
            }
        }

        if (saved)
        {
            PluginStateChanged?.Invoke(ClientPluginIds.WebPreviewStudio);
        }

        return saved;
    }

    public bool SaveWebPreviewStudioConfig(WebPreviewStudioConfig config) =>
        SaveWebPreviewStudioConfig(config, out _);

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
            _optedOutMarketplaces.Clear();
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
                    if (dto?.OptedOutMarketplaces is not null)
                    {
                        foreach (var id in dto.OptedOutMarketplaces)
                        {
                            if (!string.IsNullOrWhiteSpace(id))
                            {
                                _optedOutMarketplaces.Add(id.Trim());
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
            _unreadableSecrets.Clear();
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
                            if (string.IsNullOrEmpty(k) || string.IsNullOrWhiteSpace(v)) continue;
                            // Windows DPAPI entries decrypt per local user. When a blob cannot be
                            // read (different machine/user, corrupt, or non-Windows) it is NOT used
                            // as a Bearer token — but it is preserved verbatim so a later save of
                            // some other secret never wipes the roamed key. Legacy plaintext keys
                            // (no prefix) remain readable so earlier installs keep working.
                            if (v.StartsWith(SecretProtectionPrefix, StringComparison.Ordinal))
                            {
                                var decrypted = ProtectedSecret.TryUnprotect(v);
                                if (!string.IsNullOrWhiteSpace(decrypted)) _secrets[k] = decrypted;
                                else _unreadableSecrets[k] = v;
                            }
                            else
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

    private bool TrySaveStoreLocked(out string? error)
    {
        var dto = new ClientPluginStoreState
        {
            Version = 1,
            Plugins = new Dictionary<string, ClientPluginEntryState>(_entries, StringComparer.Ordinal),
            OptedOutMarketplaces = _optedOutMarketplaces.Count > 0
                ? _optedOutMarketplaces.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToArray()
                : null,
        };
        var written = WriteAtomicJson(_storePath,
            JsonSerializer.Serialize(dto, ZCodeJson.Info<ClientPluginStoreState>()), restrictedPermissions: false);
        error = written ? null : $"无法写入 {_storePath}";
        return written;
    }

    private bool TrySaveSecretsLocked(out string? error)
    {
        var persisted = new Dictionary<string, string>(_secrets.Count + _unreadableSecrets.Count,
            StringComparer.Ordinal);

        // Unreadable cross-machine/cross-user blobs survive every save unless the key itself is
        // overwritten (it is then in _secrets) or explicitly cleared from _secrets/_unreadableSecrets.
        foreach (var (key, rawBlob) in _unreadableSecrets)
        {
            if (!_secrets.ContainsKey(key))
                persisted[key] = rawBlob;
        }

        foreach (var (key, value) in _secrets)
        {
            if (!ProtectedSecret.TryProtect(value, out var protectedValue))
            {
                // Fail closed: never write the plaintext key when DPAPI cannot seal it.
                error = "Windows DPAPI 加密失败，未写入明文密钥";
                return false;
            }

            persisted[key] = protectedValue;
        }

        var dto = new ClientPluginSecretsState
        {
            Version = 1,
            Secrets = persisted,
        };
        var written = WriteAtomicJson(_secretsPath,
            JsonSerializer.Serialize(dto, ZCodeJson.Info<ClientPluginSecretsState>()), restrictedPermissions: true);
        error = written ? null : $"无法写入 {_secretsPath}";
        return written;
    }

    /// <summary>Prefix marking a secret body that must be passed through DPAPI before storage.</summary>
    public const string SecretProtectionPrefix = "dpapi:";

    /// <summary>
    /// Best-effort store write. Returns <c>true</c> only when the temp file was renamed into place,
    /// so user-initiated saves can report a real failure instead of a false "saved".
    /// </summary>
    private static bool WriteAtomicJson(string path, string json, bool restrictedPermissions)
    {
        // Unique temp name: two concurrent registries (or a stale leftover) never collide, and a
        // failed write can never be mistaken for a half-written shared ".tmp" file.
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        var restrict = restrictedPermissions && !OperatingSystem.IsWindows();
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // On Unix the file is born 0600 (CreateNew): there is no window where the secret file is
            // world-readable between Create and chmod.
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (restrict && !OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(tmp, options))
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Never crash the UI when local profile storage is temporarily read-only.
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Leftover temp files are harmless.
            }
            return false;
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

/// <summary>
/// Per-user secret protection for the local plugin store. On Windows the value is sealed with
/// Windows DPAPI (<c>CryptProtectData</c>/<c>CryptUnprotectData</c>, current user scope) and stored
/// as <c>"dpapi:" + base64(blob)</c>; every other platform stores the plaintext value (the file is
/// already created with 0600 permissions). Only <c>[LibraryImport]</c> is used: no DllImport, no
/// extra NuGet packages, and the blittable <c>DATA_BLOB</c> keeps NativeAOT/trimming happy.
/// </summary>
internal static partial class ProtectedSecret
{
    private const int CryptProtectUiForbidden = 0x1;
    private const string Prefix = ClientPluginRegistry.SecretProtectionPrefix;

    /// <summary>
    /// Encrypt for at-rest storage. On Windows a DPAPI failure is reported as <c>false</c> (and an
    /// empty <paramref name="protectedValue"/>) so callers fail closed instead of silently
    /// downgrading the key to plaintext; other platforms store the plaintext in the 0600 file.
    /// </summary>
    public static bool TryProtect(string plaintext, out string protectedValue)
    {
        protectedValue = plaintext;
        if (string.IsNullOrEmpty(plaintext) || !OperatingSystem.IsWindows()) return true;

        try
        {
            var blob = DpapiProtect(plaintext);
            if (blob is null || blob.Length == 0)
            {
                protectedValue = string.Empty;
                return false;
            }

            protectedValue = Prefix + Convert.ToBase64String(blob);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            protectedValue = string.Empty;
            return false;
        }
    }

    /// <summary>Decrypt a <c>"dpapi:"</c> body; returns <c>null</c> when it cannot be read.</summary>
    public static string? TryUnprotect(string stored)
    {
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal)) return stored;
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var bytes = Convert.FromBase64String(stored[Prefix.Length..]);
            if (bytes.Length == 0) return null;
            return DpapiUnprotect(bytes);
        }
        catch (Exception ex) when (ex is FormatException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static byte[]? DpapiProtect(string plaintext)
    {
        var data = Encoding.UTF8.GetBytes(plaintext);
        var handle = Marshal.AllocHGlobal(data.Length);
        var outBlob = default(DataBlob);
        var inBlob = new DataBlob { Size = (uint)data.Length, Data = handle };
        try
        {
            Marshal.Copy(data, 0, handle, data.Length);
            if (!CryptProtectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, ref outBlob))
            {
                return null;
            }

            return CopyBlob(ref outBlob);
        }
        finally
        {
            Array.Clear(data);
            Marshal.FreeHGlobal(handle);
            if (outBlob.Data != IntPtr.Zero) LocalFree(outBlob.Data);
        }
    }

    private static string? DpapiUnprotect(byte[] protectedBytes)
    {
        var handle = Marshal.AllocHGlobal(protectedBytes.Length);
        var outBlob = default(DataBlob);
        var inBlob = new DataBlob { Size = (uint)protectedBytes.Length, Data = handle };
        try
        {
            Marshal.Copy(protectedBytes, 0, handle, protectedBytes.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden, ref outBlob))
            {
                return null;
            }

            var plain = CopyBlob(ref outBlob);
            if (plain is null) return null;
            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                Array.Clear(plain);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(handle);
            if (outBlob.Data != IntPtr.Zero) LocalFree(outBlob.Data);
        }
    }

    private static byte[]? CopyBlob(ref DataBlob blob)
    {
        if (blob.Data == IntPtr.Zero || blob.Size == 0) return [];
        var copy = new byte[blob.Size];
        Marshal.Copy(blob.Data, copy, 0, (int)blob.Size);
        return copy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint Size;
        public IntPtr Data;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(ref DataBlob pDataIn, IntPtr szDataDescr,
        IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, ref DataBlob pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, ref DataBlob pDataOut);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr hMem);
}
