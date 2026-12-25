using ZCode.Rpc;
using ZCode.Services;

namespace ZCode.App.Platform;

/// <summary>
/// Finds <c>zcode-hostd</c> without any hard-coded absolute path:
/// <list type="number">
/// <item><c>ZCODE_HOSTD_PATH</c> environment override (CI, dev, installed layouts);</item>
/// <item>next to the app binary, then <c>hostd/</c> beside it (both RIDs);</item>
/// <item><c>PATH</c> lookup with the platform executable suffix.</item>
/// </list>
/// Arguments default to <c>--stdio</c>; <c>ZCODE_HOSTD_ARGS</c> overrides (space separated).
/// </summary>
public static class HostProcessLocator
{
    public const string ExecutableBaseName = "zcode-hostd";

    public static bool TryLocate(out HostLaunchSpec spec, out string reason)
    {
        string executableName = OperatingSystem.IsWindows()
            ? ExecutableBaseName + ".exe"
            : ExecutableBaseName;

        var overridePath = Environment.GetEnvironmentVariable("ZCODE_HOSTD_PATH");
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            spec = Build(Path.GetFullPath(overridePath));
            reason = string.Empty;
            return true;
        }

        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, executableName),
            Path.Combine(AppContext.BaseDirectory, "hostd", executableName),
        };

        var pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathVariable))
        {
            foreach (var directory in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    candidates.Add(Path.Combine(directory.Trim(), executableName));
                }
                catch (ArgumentException)
                {
                    // Malformed PATH entry: ignore it.
                }
            }
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                spec = Build(candidate);
                reason = string.Empty;
                return true;
            }
        }

        spec = null!;
        reason = overridePath is { Length: > 0 }
            ? $"ZCODE_HOSTD_PATH='{overridePath}' does not exist"
            : $"{executableName} not found next to {AppContext.BaseDirectory}, in hostd/, or on PATH";
        return false;
    }

    private static HostLaunchSpec Build(string executablePath)
    {
        var arguments = new List<string>();
        var overrideArgs = Environment.GetEnvironmentVariable("ZCODE_HOSTD_ARGS");
        if (!string.IsNullOrWhiteSpace(overrideArgs))
        {
            // Quote-aware: a Windows workspace path may contain spaces and must stay one argv.
            arguments.AddRange(CommandLineSplitter.Split(overrideArgs));
        }
        // hostd speaks NDJSON over stdio by default (no subcommand); extra flags come from
        // ZCODE_HOSTD_ARGS (e.g. --home=... --workspace=... --trace).

        return new HostLaunchSpec
        {
            FileName = executablePath,
            Arguments = arguments,
            WorkingDirectory = Path.GetDirectoryName(executablePath),
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                // Keep hostd diagnostics structured and off our stdout.
                ["ZCODE_LOG_STREAM"] = "stderr",
                ["RUST_BACKTRACE"] = "1",
            },
        };
    }
}
