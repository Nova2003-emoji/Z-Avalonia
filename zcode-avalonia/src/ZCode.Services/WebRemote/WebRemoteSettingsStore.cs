using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Services.ClientPlugins;

namespace ZCode.Services.WebRemote;

/// <summary>
/// Persists local Web Remote configuration (<c>web-remote.json</c>) and its access token
/// (<c>web-remote.secrets.json</c>) atomically.
/// <para>
/// Token protection mirrors <see cref="ClientPluginRegistry"/>: POSIX creates the secret file
/// atomically with <c>0600</c> permissions; Windows seals the token with per-user DPAPI
/// (<c>CryptProtectData</c>) and fails closed rather than writing plaintext.
/// </para>
/// </summary>
public sealed class WebRemoteSettingsStore
{
    private readonly Lock _gate = new();
    private readonly string _configPath;
    private readonly string _secretsPath;
    private WebRemoteConfigState _config = new();
    private string? _accessToken;
    private string? _unreadableProtectedToken;

    public WebRemoteSettingsStore(string? configPath = null, string? secretsPath = null)
    {
        _configPath = string.IsNullOrWhiteSpace(configPath) ? DefaultConfigPath() : configPath;
        _secretsPath = string.IsNullOrWhiteSpace(secretsPath)
            ? DeriveSecretsPath(_configPath)
            : secretsPath;
        Load();
    }

    public string ConfigPath => _configPath;

    public string SecretsPath => _secretsPath;

    public static string DefaultConfigPath()
    {
        var home = Environment.GetEnvironmentVariable("ZCODE_HOME");
        if (string.IsNullOrWhiteSpace(home))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            home = Path.Combine(string.IsNullOrEmpty(profile) ? "." : profile, ".zcode");
        }

        return Path.Combine(home, "web-remote.json");
    }

    private static string DeriveSecretsPath(string configPath)
    {
        var dir = Path.GetDirectoryName(configPath) ?? ".";
        var name = Path.GetFileNameWithoutExtension(configPath);
        return Path.Combine(dir, $"{name}.secrets.json");
    }

    public static bool IsValidPort(int port) =>
        port is >= WebRemoteConfigState.MinPort and <= WebRemoteConfigState.MaxPort;

    /// <summary>Generate a cryptographically random 32-byte URL-safe Base64 token (256-bit entropy).</summary>
    public static string GenerateAccessToken()
    {
        Span<byte> raw = stackalloc byte[32];
        RandomNumberGenerator.Fill(raw);
        return Convert.ToBase64String(raw)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    public WebRemoteConfigState GetConfig()
    {
        lock (_gate) return _config;
    }

    public string? GetAccessToken()
    {
        lock (_gate) return _accessToken;
    }

    /// <summary>
    /// Ensure an access token exists (generating and persisting one if missing) and return it.
    /// </summary>
    public bool EnsureAccessToken(out string token, out string? error)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(_accessToken))
            {
                token = _accessToken;
                error = null;
                return true;
            }

            var generated = GenerateAccessToken();
            var previousToken = _accessToken;
            var previousUnreadable = _unreadableProtectedToken;
            _accessToken = generated;
            _unreadableProtectedToken = null;

            if (!TrySaveSecretsLocked(out error))
            {
                _accessToken = previousToken;
                _unreadableProtectedToken = previousUnreadable;
                token = string.Empty;
                return false;
            }

            token = generated;
            return true;
        }
    }

    /// <summary>Replace the stored access token with a freshly generated 256-bit token.</summary>
    public bool RegenerateAccessToken(out string newToken, out string? error)
    {
        lock (_gate)
        {
            var generated = GenerateAccessToken();
            var previousToken = _accessToken;
            var previousUnreadable = _unreadableProtectedToken;
            _accessToken = generated;
            _unreadableProtectedToken = null;

            if (!TrySaveSecretsLocked(out error))
            {
                _accessToken = previousToken;
                _unreadableProtectedToken = previousUnreadable;
                newToken = string.Empty;
                return false;
            }

            newToken = generated;
            return true;
        }
    }

    /// <summary>Validate and persist non-secret configuration atomically.</summary>
    public bool SaveConfig(WebRemoteConfigState config, out string? error)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!IsValidPort(config.Port))
        {
            error = $"端口必须在 {WebRemoteConfigState.MinPort}–{WebRemoteConfigState.MaxPort} 之间";
            return false;
        }

        var normalized = new WebRemoteConfigState
        {
            Version = 1,
            Enabled = config.Enabled,
            BindMode = WebRemoteBindModes.ToWireValue(WebRemoteBindModes.Parse(config.BindMode)),
            Port = config.Port,
        };

        lock (_gate)
        {
            var previous = _config;
            _config = normalized;
            if (!TrySaveConfigLocked(out error))
            {
                _config = previous;
                return false;
            }

            return true;
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            _config = new WebRemoteConfigState();
            try
            {
                if (File.Exists(_configPath))
                {
                    var text = File.ReadAllText(_configPath);
                    var dto = JsonSerializer.Deserialize(text, ZCodeJson.Info<WebRemoteConfigState>());
                    if (dto is not null)
                    {
                        var port = IsValidPort(dto.Port) ? dto.Port : WebRemoteConfigState.DefaultPort;
                        _config = new WebRemoteConfigState
                        {
                            Version = 1,
                            Enabled = dto.Enabled,
                            BindMode = WebRemoteBindModes.ToWireValue(WebRemoteBindModes.Parse(dto.BindMode)),
                            Port = port,
                        };
                    }
                }
            }
            catch
            {
                // Corrupt config falls back safely to disabled defaults.
                _config = new WebRemoteConfigState();
            }

            _accessToken = null;
            _unreadableProtectedToken = null;
            try
            {
                if (File.Exists(_secretsPath))
                {
                    var text = File.ReadAllText(_secretsPath);
                    var dto = JsonSerializer.Deserialize(text, ZCodeJson.Info<WebRemoteSecretState>());
                    if (!string.IsNullOrWhiteSpace(dto?.AccessToken))
                    {
                        var raw = dto.AccessToken;
                        if (raw.StartsWith(ClientPluginRegistry.SecretProtectionPrefix, StringComparison.Ordinal))
                        {
                            var decrypted = ProtectedSecret.TryUnprotect(raw);
                            if (!string.IsNullOrWhiteSpace(decrypted)) _accessToken = decrypted;
                            else _unreadableProtectedToken = raw;
                        }
                        else
                        {
                            _accessToken = raw.Trim();
                        }
                    }
                }
            }
            catch
            {
                _accessToken = null;
            }
        }
    }

    private bool TrySaveConfigLocked(out string? error)
    {
        var json = JsonSerializer.Serialize(_config, ZCodeJson.Info<WebRemoteConfigState>());
        var ok = WriteAtomicJson(_configPath, json, restrictedPermissions: false);
        error = ok ? null : $"无法写入配置文件 {_configPath}";
        return ok;
    }

    private bool TrySaveSecretsLocked(out string? error)
    {
        string? persistedToken = null;
        if (!string.IsNullOrWhiteSpace(_accessToken))
        {
            if (!ProtectedSecret.TryProtect(_accessToken, out var sealedValue))
            {
                error = "Windows DPAPI 加密失败，未写入明文令牌";
                return false;
            }
            persistedToken = sealedValue;
        }
        else if (!string.IsNullOrWhiteSpace(_unreadableProtectedToken))
        {
            persistedToken = _unreadableProtectedToken;
        }

        var dto = new WebRemoteSecretState
        {
            Version = 1,
            AccessToken = persistedToken,
        };
        var json = JsonSerializer.Serialize(dto, ZCodeJson.Info<WebRemoteSecretState>());
        var ok = WriteAtomicJson(_secretsPath, json, restrictedPermissions: true);
        error = ok ? null : $"无法写入密钥文件 {_secretsPath}";
        return ok;
    }

    private static bool WriteAtomicJson(string path, string json, bool restrictedPermissions)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (restrictedPermissions && !OperatingSystem.IsWindows())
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
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Ignore leftover temp cleanup failures.
            }
            return false;
        }
    }
}
