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
        string? InstanceDir);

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
            return new ActivationResult(false, null, null, null, null);
        }

        var existingDataRoot = getEnv(PortableDirEnvVar)?.Trim();
        var dataRoot = !string.IsNullOrWhiteSpace(existingDataRoot)
            ? Path.GetFullPath(existingDataRoot)
            : Path.GetFullPath(Path.Combine(root, "data"));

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

        setEnv(PortableDirEnvVar, dataRoot);
        setEnv("ZCODE_HOME", zcodeHome);
        setEnv("ZCODE_GUI_STATE_DIR", stateDir);

        return new ActivationResult(true, dataRoot, zcodeHome, stateDir, instanceDir);
    }

    public static string? GetActivePortableDir(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var val = getEnv(PortableDirEnvVar)?.Trim();
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }
}
