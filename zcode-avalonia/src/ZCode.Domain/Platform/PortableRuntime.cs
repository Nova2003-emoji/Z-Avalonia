namespace ZCode.Domain.Platform;

/// <summary>
/// Self-contained portable mode detector and environment initializer.
/// <para>
/// Portable mode activates when any of the following is present at process startup:
/// <list type="bullet">
/// <item><c>--portable</c> command-line flag;</item>
/// <item><c>ZCODE_PORTABLE=1</c> (or <c>true</c>) environment variable;</item>
/// <item>a marker file <c>portable.flag</c> or <c>zcode.portable</c> next to the executable.</item>
/// </list>
/// When active, all ZCode client and host data (SQLite DB, settings, providers, layout, client
/// plugins, secrets, single-instance lock, and state) stay inside <c>&lt;AppDir&gt;/data/</c>
/// with zero writes to <c>%USERPROFILE%\.zcode</c> or <c>%APPDATA%</c>.
/// </para>
/// <para>
/// Portable mode is only honoured when <c>data/</c> is actually writable: on a read-only USB
/// stick / read-only install the runtime falls back to the standard user profile instead of
/// leaving <c>ZCODE_PORTABLE_DIR</c> pointing at a directory where the single-instance lock
/// cannot be created.
/// </para>
/// </summary>
public static class PortableRuntime
{
    public const string PortableFlagFileName = "portable.flag";
    public const string AltPortableFlagFileName = "zcode.portable";
    public const string PortableDirEnvVar = "ZCODE_PORTABLE_DIR";
    public const string PortableToggleEnvVar = "ZCODE_PORTABLE";

    public sealed record ActivationResult(
        bool IsPortable,
        string? DataRoot,
        string? ZCodeHome,
        string? StateDir,
        string? InstanceDir,
        string? FallbackReason = null);

    /// <summary>
    /// Human-readable reason recorded when portable mode was requested but the data root turned
    /// out to be read-only and the runtime fell back to standard user-profile storage.
    /// </summary>
    public static string? PortableFallbackReason { get; private set; }

    public static bool ShouldActivate(string[]? args, string baseDirectory, Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;

        if (args is not null)
        {
            foreach (var arg in args)
            {
                if (string.Equals(arg, "--portable", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        var envToggle = getEnv(PortableToggleEnvVar)?.Trim();
        if (string.Equals(envToggle, "1", StringComparison.Ordinal)
            || string.Equals(envToggle, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(getEnv(PortableDirEnvVar)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            if (File.Exists(Path.Combine(baseDirectory, PortableFlagFileName))
                || File.Exists(Path.Combine(baseDirectory, AltPortableFlagFileName)))
            {
                return true;
            }
        }

        return false;
    }

    public static ActivationResult Initialize(
        string[]? args,
        string? baseDirectory = null,
        Func<string, string?>? getEnv = null,
        Action<string, string>? setEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        setEnv ??= Environment.SetEnvironmentVariable;
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;

        if (!ShouldActivate(args, root, getEnv))
        {
            PortableFallbackReason = null;
            return new ActivationResult(false, null, null, null, null);
        }

        var existingDataRoot = getEnv(PortableDirEnvVar)?.Trim();
        var dataRoot = !string.IsNullOrWhiteSpace(existingDataRoot)
            ? Path.GetFullPath(existingDataRoot)
            : Path.GetFullPath(Path.Combine(root, "data"));

        if (!EnsureWritable(dataRoot, out var writeError))
        {
            // Read-only portable medium: never point the runtime (or the single-instance lock) at a
            // directory it cannot write; fall back cleanly to the normal per-user profile.
            var reason = $"便携模式目录不可写，已回退到用户配置目录：{dataRoot}（{writeError}）";
            PortableFallbackReason = reason;
            setEnv(PortableDirEnvVar, string.Empty);
            return new ActivationResult(false, null, null, null, null, reason);
        }

        var zcodeHome = getEnv("ZCODE_HOME")?.Trim();
        if (string.IsNullOrWhiteSpace(zcodeHome))
        {
            zcodeHome = Path.Combine(dataRoot, ".zcode");
        }

        var stateDir = getEnv("ZCODE_GUI_STATE_DIR")?.Trim();
        if (string.IsNullOrWhiteSpace(stateDir))
        {
            stateDir = Path.Combine(dataRoot, "state");
        }

        var instanceDir = Path.Combine(dataRoot, "instance");

        try
        {
            Directory.CreateDirectory(dataRoot);
            Directory.CreateDirectory(zcodeHome);
            Directory.CreateDirectory(stateDir);
            Directory.CreateDirectory(instanceDir);
        }
        catch
        {
            // Keep startup resilient if a directory is temporarily read-only.
        }

        PortableFallbackReason = null;
        setEnv(PortableDirEnvVar, dataRoot);
        setEnv("ZCODE_HOME", zcodeHome);
        setEnv("ZCODE_GUI_STATE_DIR", stateDir);

        return new ActivationResult(true, dataRoot, zcodeHome, stateDir, instanceDir);
    }

    /// <summary>Create the directory and prove it is writable with a tiny probe file.</summary>
    private static bool EnsureWritable(string dataRoot, out string error)
    {
        error = string.Empty;
        var probe = Path.Combine(dataRoot, $".zcode-write-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dataRoot);
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.WriteByte(0);
            }

            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            error = ex.Message;
            return false;
        }
        catch (IOException ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(probe)) File.Delete(probe);
            }
            catch
            {
                // Best-effort probe cleanup.
            }
        }
    }

    public static string? GetActivePortableDir(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var val = getEnv(PortableDirEnvVar)?.Trim();
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }
}
