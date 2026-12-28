using System.Buffers;
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host.Host;

namespace ZCode.Host.Security;

public sealed class CredentialStoreException : Exception
{
    public const string StorageUnavailable = "CREDENTIAL_SECURE_STORAGE_UNAVAILABLE";
    public const string DecryptFailed = "ZCODE_CREDENTIAL_DECRYPT_FAILED";
    public const string StoreInvalid = "CREDENTIAL_STORE_INVALID";

    public CredentialStoreException(string code, string message) : base(message)
    {
        ErrorCode = code;
    }

    public string ErrorCode { get; }
}

/// <summary>
/// Byte-exact .NET 10 NativeAOT port of <c>zcode-core/src/credsec.rs</c>.
/// Supports <c>enc:v2:&lt;source&gt;:&lt;fingerprint&gt;:&lt;iv&gt;.&lt;tag&gt;.&lt;ct&gt;</c> (AES-256-GCM, base64url-no-pad, no AAD),
/// legacy <c>enc:v1:&lt;iv&gt;.&lt;tag&gt;.&lt;ct&gt;</c> decrypt, Windows <c>CredReadW</c> OS store read,
/// managed sibling <c>credential-secret</c> file, and atomic <c>0600</c> <c>credentials.json</c> updates.
/// </summary>
public sealed partial class CredentialStore
{
    public const string SystemPrefix = "enc:v2:";
    public const string LegacyPrefix = "enc:v1:";
    public const string SourceFileName = "credential-source";
    public const string SecretFileName = "credential-secret";
    public const int FingerprintLen = 24;
    public const int MinSecretBytes = 32;
    public const int MaxSecretBytes = 4096;
    public const long MaxContainerBytes = 64L * 1024 * 1024;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;

    private static readonly Lock ProcessStoreGate = new();
    private readonly string _homeDir;

    public CredentialStore(string credentialsPath, string homeDir)
    {
        CredentialsPath = Path.GetFullPath(credentialsPath);
        _homeDir = homeDir;
    }

    public string CredentialsPath { get; }
    public string DirectoryPath => Path.GetDirectoryName(CredentialsPath) ?? ".";
    public string SecretFilePath => Path.Combine(DirectoryPath, SecretFileName);
    public string SourceFilePath => Path.Combine(DirectoryPath, SourceFileName);

    public static CredentialStore Resolve(ZCodePaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var envFile = Environment.GetEnvironmentVariable("ZCODE_CREDENTIALS_FILE")?.Trim();
        if (!string.IsNullOrEmpty(envFile) && Path.IsPathFullyQualified(envFile))
            return new CredentialStore(envFile, paths.HomeDir);

        var envBase = Environment.GetEnvironmentVariable("ZCODE_DATA_BASE_DIR")?.Trim();
        if (!string.IsNullOrEmpty(envBase) && Path.IsPathFullyQualified(envBase))
            return new CredentialStore(Path.Combine(envBase, ".zcode", "v2", "credentials.json"), paths.HomeDir);

        return new CredentialStore(Path.Combine(paths.HomeDir, ".zcode", "v2", "credentials.json"), paths.HomeDir);
    }

    public void EnsureDir()
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            throw new CredentialStoreException(CredentialStoreException.StorageUnavailable, $"credentials dir: {ex.Message}");
        }
    }

    public Dictionary<string, string> LoadRaw()
    {
        if (!File.Exists(CredentialsPath))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        var fi = new FileInfo(CredentialsPath);
        if (fi.Length > MaxContainerBytes)
            throw new CredentialStoreException(CredentialStoreException.StoreInvalid, "credentials container exceeds 64 MiB");

        try
        {
            var bytes = File.ReadAllBytes(CredentialsPath);
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new CredentialStoreException(CredentialStoreException.StoreInvalid, "credentials.json must be a JSON object");

            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                    map[prop.Name] = prop.Value.GetString() ?? string.Empty;
            }
            return map;
        }
        catch (CredentialStoreException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CredentialStoreException(CredentialStoreException.StoreInvalid, $"credentials.json parse: {ex.Message}");
        }
    }

    public string? Get(string key)
    {
        lock (ProcessStoreGate)
        {
            var raw = LoadRaw();
            if (!raw.TryGetValue(key, out var val))
                return null;
            return Decrypt(val);
        }
    }

    public Dictionary<string, string> GetMany(IEnumerable<string> keys)
    {
        lock (ProcessStoreGate)
        {
            var raw = LoadRaw();
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var k in keys)
            {
                if (raw.TryGetValue(k, out var val))
                    result[k] = Decrypt(val);
            }
            return result;
        }
    }

    public void UpdateMany(IReadOnlyList<(string Key, string? Value)> updates)
    {
        lock (ProcessStoreGate)
        {
            EnsureDir();
            var raw = LoadRaw();
            foreach (var (key, value) in updates)
            {
                if (value is null)
                {
                    raw.Remove(key);
                }
                else
                {
                    raw[key] = Encrypt(value);
                }
            }

            WriteContainerAtomic(raw);
        }
    }

    public string Encrypt(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (plaintext.Length == 0)
            throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "cannot encrypt empty credential");

        var (key, source) = ResolveKeyMaterial(create: true);
        return SealV2(plaintext, key, source);
    }

    public string Decrypt(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (!value.StartsWith("enc:", StringComparison.Ordinal))
            return value; // Official plaintext migration path

        if (value.StartsWith(SystemPrefix, StringComparison.Ordinal))
            return DecryptV2(value);

        if (value.StartsWith(LegacyPrefix, StringComparison.Ordinal))
            return DecryptV1(value);

        throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "unsupported encrypted credential");
    }

    // ── AES-256-GCM Seal / Open (Byte-exact match to credsec.rs) ────────────────────────────────

    public static string SealV2(string plaintext, byte[] key32, string source)
    {
        if (key32.Length != 32)
            throw new ArgumentException("AES-256 key must be 32 bytes.", nameof(key32));

        var ptBytes = Encoding.UTF8.GetBytes(plaintext);
        var iv = RandomNumberGenerator.GetBytes(NonceBytes);
        var ct = new byte[ptBytes.Length];
        var tag = new byte[TagBytes];

        using (var aes = new AesGcm(key32, TagBytes))
        {
            aes.Encrypt(iv, ptBytes, ct, tag);
        }

        var fp = ComputeFingerprint(key32);
        var ivB64 = Base64Url.EncodeToString(iv);
        var tagB64 = Base64Url.EncodeToString(tag);
        var ctB64 = Base64Url.EncodeToString(ct);

        return $"{SystemPrefix}{source}:{fp}:{ivB64}.{tagB64}.{ctB64}";
    }

    private string DecryptV2(string encoded)
    {
        var body = encoded[SystemPrefix.Length..];
        var outer = body.Split(':');
        if (outer.Length != 3 || outer.Any(string.IsNullOrEmpty))
            throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "malformed enc:v2 envelope");

        var source = outer[0];
        var recordedFp = outer[1];
        var payload = outer[2];

        if (source is not ("os" or "env"))
            throw new CredentialStoreException(CredentialStoreException.DecryptFailed, $"invalid enc:v2 source: {source}");

        if (recordedFp.Length != FingerprintLen || !recordedFp.All(char.IsAsciiHexDigit))
            throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "invalid enc:v2 fingerprint");

        var (key, _) = ResolveKeyMaterial(create: false, forceOs: source == "os");
        var actualFp = ComputeFingerprint(key);
        if (!string.Equals(actualFp, recordedFp, StringComparison.Ordinal))
            throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "credential key fingerprint mismatch");

        return OpenGcmPayload(payload, key);
    }

    private string DecryptV1(string encoded)
    {
        var payload = encoded[LegacyPrefix.Length..];
        var candidates = BuildV1CandidateKeys();
        foreach (var key in candidates)
        {
            try
            {
                return OpenGcmPayload(payload, key);
            }
            catch (CredentialStoreException)
            {
                // Try next legacy key candidate
            }
        }
        throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "unable to decrypt enc:v1 credential");
    }

    private static string OpenGcmPayload(string payload, byte[] key32)
    {
        var parts = payload.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty))
            throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "malformed encrypted payload");

        byte[] iv, tag, ct;
        try
        {
            iv = Base64Url.DecodeFromChars(parts[0]);
            tag = Base64Url.DecodeFromChars(parts[1]);
            ct = Base64Url.DecodeFromChars(parts[2]);
        }
        catch (Exception ex)
        {
            throw new CredentialStoreException(CredentialStoreException.DecryptFailed, $"invalid base64url: {ex.Message}");
        }

        if (iv.Length != NonceBytes || tag.Length != TagBytes)
            throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "invalid nonce or tag length");

        var pt = new byte[ct.Length];
        try
        {
            using var aes = new AesGcm(key32, TagBytes);
            aes.Decrypt(iv, ct, tag, pt);
            return Encoding.UTF8.GetString(pt);
        }
        catch (CryptographicException)
        {
            throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "AES-GCM authentication failed");
        }
    }

    public static string ComputeFingerprint(byte[] key32)
    {
        var hash = SHA256.HashData(key32);
        return Convert.ToHexStringLower(hash)[..FingerprintLen];
    }

    // ── Master Key Resolution (Exact precedence from credsec.rs) ────────────────────────────────

    private (byte[] Key, string Source) ResolveKeyMaterial(bool create, bool forceOs = false)
    {
        // 1. Explicit environment override always wins
        var envSecret = Environment.GetEnvironmentVariable("ZCODE_CREDENTIAL_SECRET");
        if (!string.IsNullOrWhiteSpace(envSecret))
        {
            return (SHA256.HashData(Encoding.UTF8.GetBytes(envSecret)), "env");
        }

        var envSecretFile = Environment.GetEnvironmentVariable("ZCODE_CREDENTIAL_SECRET_FILE")?.Trim();
        if (!string.IsNullOrEmpty(envSecretFile))
        {
            var rawBytes = ReadValidatedSecretFile(envSecretFile);
            return (SHA256.HashData(rawBytes), "env");
        }

        // 2. OS store if pinned via credential-source == "os\n" or container has enc:v2:os:
        if (forceOs || IsOsPinned())
        {
            return (ReadOsKey(), "os");
        }

        // 3. Managed sibling <dir>/credential-secret
        if (TryReadManagedSecret(out var managedBytes))
        {
            return (SHA256.HashData(managedBytes), "env");
        }

        // 4. First-time creation (only when create == true and container has no encrypted values)
        if (!create)
        {
            throw new CredentialStoreException(
                CredentialStoreException.StorageUnavailable,
                "credential secret missing and create=false");
        }

        if (ContainerHasEncryptedValues())
        {
            throw new CredentialStoreException(
                CredentialStoreException.StorageUnavailable,
                "refusing to create replacement secret while encrypted credentials exist");
        }

        EnsureDir();
        var generated = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var generatedBytes = Encoding.ASCII.GetBytes(generated);
        WriteSecretFileExclusive(SecretFilePath, generatedBytes);

        // Re-read from disk so concurrent writers agree on the winner
        var finalBytes = ReadValidatedSecretFile(SecretFilePath);
        return (SHA256.HashData(finalBytes), "env");
    }

    private bool IsOsPinned()
    {
        try
        {
            if (File.Exists(SourceFilePath))
            {
                var bytes = File.ReadAllBytes(SourceFilePath);
                if (bytes.Length == 3 && bytes[0] == (byte)'o' && bytes[1] == (byte)'s' && bytes[2] == (byte)'\n')
                    return true;
            }
        }
        catch { }

        try
        {
            if (File.Exists(CredentialsPath))
            {
                var raw = LoadRaw();
                foreach (var val in raw.Values)
                {
                    if (val.StartsWith("enc:v2:os:", StringComparison.Ordinal))
                        return true;
                }
            }
        }
        catch { }

        return false;
    }

    private bool ContainerHasEncryptedValues()
    {
        if (!File.Exists(CredentialsPath))
            return false;

        try
        {
            var raw = LoadRaw();
            return raw.Values.Any(v => v.StartsWith(SystemPrefix, StringComparison.Ordinal)
                                    || v.StartsWith(LegacyPrefix, StringComparison.Ordinal));
        }
        catch
        {
            // Unparseable container -> refuse to create replacement key!
            return true;
        }
    }

    private bool TryReadManagedSecret(out byte[] bytes)
    {
        bytes = [];
        if (!File.Exists(SecretFilePath))
            return false;

        // Retry empty file 4x (crash placeholder guard matching credsec.rs)
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var fi = new FileInfo(SecretFilePath);
            if (fi.Length > 0) break;
            Thread.Sleep(10);
        }

        var finalInfo = new FileInfo(SecretFilePath);
        if (finalInfo.Length == 0)
            return false;

        bytes = ReadValidatedSecretFile(SecretFilePath);
        return true;
    }

    private static byte[] ReadValidatedSecretFile(string path)
    {
        if (!File.Exists(path))
            throw new CredentialStoreException(CredentialStoreException.StorageUnavailable, $"secret file missing: {path}");

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(path);
                if ((mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                           | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
                {
                    throw new CredentialStoreException(
                        CredentialStoreException.StorageUnavailable,
                        "credential-secret permissions are too permissive (must be owner-only)");
                }
            }
            catch (CredentialStoreException) { throw; }
            catch { }
        }

        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < MinSecretBytes || bytes.Length > MaxSecretBytes)
        {
            throw new CredentialStoreException(
                CredentialStoreException.StorageUnavailable,
                $"credential-secret length {bytes.Length} outside {MinSecretBytes}..={MaxSecretBytes}");
        }
        return bytes;
    }

    private static void WriteSecretFileExclusive(string path, byte[] bytes)
    {
        if (File.Exists(path) && new FileInfo(path).Length > 0)
            return;

        var parent = Path.GetDirectoryName(path) ?? ".";
        var tmp = Path.Combine(parent, $".credential-secret.{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}.tmp");
        try
        {
            File.WriteAllBytes(tmp, bytes);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }

            if (!File.Exists(path) || new FileInfo(path).Length == 0)
            {
                File.Move(tmp, path, overwrite: true);
            }
            else
            {
                File.Delete(tmp);
            }
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { }
            throw new CredentialStoreException(CredentialStoreException.StorageUnavailable, $"write credential-secret: {ex.Message}");
        }
    }

    private List<byte[]> BuildV1CandidateKeys()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<byte[]>();

        void Add(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            var hex = Convert.ToHexStringLower(hash);
            if (seen.Add(hex))
                keys.Add(hash);
        }

        var envSecret = Environment.GetEnvironmentVariable("ZCODE_CREDENTIAL_SECRET");
        if (!string.IsNullOrWhiteSpace(envSecret))
        {
            Add(envSecret);
            Add(envSecret.Trim());
        }
        else if (File.Exists(SecretFilePath))
        {
            try
            {
                var fi = new FileInfo(SecretFilePath);
                if (fi.Length is > 0 and <= MaxSecretBytes)
                {
                    var txt = File.ReadAllText(SecretFilePath, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(txt))
                    {
                        Add(txt);
                        Add(txt.Trim());
                    }
                }
            }
            catch { }
        }

        var platform = OperatingSystem.IsWindows() ? "win32"
            : OperatingSystem.IsMacOS() ? "darwin"
            : OperatingSystem.IsLinux() ? "linux"
            : "unknown";
        var username = Environment.GetEnvironmentVariable("USER")
            ?? Environment.GetEnvironmentVariable("USERNAME")
            ?? "unknown";
        Add($"zcode-credential-fallback:{platform}:{_homeDir}:{username}");

        return keys;
    }

    private byte[] ReadOsKey()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new CredentialStoreException(
                CredentialStoreException.StorageUnavailable,
                "OS credential store is not supported on this platform; set ZCODE_CREDENTIAL_SECRET");
        }

        var absHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CredentialsPath)));
        var targetName = $"{absHash}.ZCode Credential Encryption";

        if (!CredReadW(targetName, CredTypeGeneric, 0, out nint credPtr) || credPtr == 0)
        {
            throw new CredentialStoreException(
                CredentialStoreException.StorageUnavailable,
                $"Windows Credential Manager entry not found: {targetName}");
        }

        try
        {
            // CREDENTIALW layout on 64-bit Windows:
            // offset 0: Flags (uint, 4)
            // offset 4: Type (uint, 4)
            // offset 8: TargetName (nint, 8)
            // offset 16: Comment (nint, 8)
            // offset 24: LastWritten (FILETIME, 8)
            // offset 32: CredentialBlobSize (uint, 4) + 4 pad
            // offset 40: CredentialBlob (nint, 8)
            int blobSizeOffset = nint.Size == 8 ? 32 : 24;
            int blobPtrOffset = nint.Size == 8 ? 40 : 28;
            int blobSize = Marshal.ReadInt32(credPtr, blobSizeOffset);
            nint blobPtr = Marshal.ReadIntPtr(credPtr, blobPtrOffset);

            if (blobSize <= 0 || blobSize % 2 != 0 || blobPtr == 0)
                throw new CredentialStoreException(CredentialStoreException.DecryptFailed, "invalid Windows credential blob");

            var raw = new byte[blobSize];
            Marshal.Copy(blobPtr, raw, 0, blobSize);
            var text = Encoding.Unicode.GetString(raw).Trim();
            var decoded = Base64Url.DecodeFromChars(text);
            if (decoded.Length != 32)
                throw new CredentialStoreException(CredentialStoreException.DecryptFailed, $"OS credential key must be 32 bytes, got {decoded.Length}");
            return decoded;
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    private void WriteContainerAtomic(Dictionary<string, string> raw)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            foreach (var kv in raw.OrderBy(k => k.Key, StringComparer.Ordinal))
                w.WriteString(kv.Key, kv.Value);
            w.WriteEndObject();
        }

        var tmp = Path.Combine(DirectoryPath, $".credentials.json.{Environment.ProcessId}-{DateTimeOffset.UtcNow.Ticks}.tmp");
        try
        {
            File.WriteAllBytes(tmp, buffer.WrittenSpan.ToArray());
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmp, CredentialsPath, overwrite: true);
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch { }
            throw new CredentialStoreException(CredentialStoreException.StorageUnavailable, $"write credentials.json: {ex.Message}");
        }
    }

    private const uint CredTypeGeneric = 1;

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredReadW(string target, uint type, uint flags, out nint credentialPtr);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(nint buffer);
}
