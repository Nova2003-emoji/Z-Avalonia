using System.Runtime.InteropServices;
using ZCode.Domain.Platform;

namespace ZCode.Host.Host;

public enum AgentEntryKind
{
    NativeExe,
    NodeBundle,
}

public sealed record DiscoveredAgent(
    string EntryPath,
    AgentEntryKind Kind,
    string? NodeExecutable = null,
    bool ElectronAsNode = false,
    string? BuiltinProviderConfigPath = null);

/// <summary>
/// Cross-platform ZCode path resolution, path comparison, and official agent discovery.
/// Mirrors <c>zcode-core/src/{pathutil,wininstall,agent}.rs</c> 1:1 so existing
/// <c>~/.zcode</c> databases, settings, icons, and agent layouts stay 100% compatible.
/// </summary>
public sealed class ZCodePaths
{
    public ZCodePaths(string? homeDir = null, string? zcodeHomeOverride = null)
    {
        HomeDir = string.IsNullOrWhiteSpace(homeDir) ? ResolveHomeDir() : homeDir;
        ZCodeHome = ResolveZCodeHome(HomeDir, zcodeHomeOverride);
    }

    public string HomeDir { get; }

    /// <summary>
    /// <c>$ZCODE_HOME</c> if non-empty, otherwise <c>&lt;home&gt;/.zcode</c>.
    /// Used by <c>project-icons.json</c> and sidecar configs.
    /// </summary>
    public string ZCodeHome { get; }

    /// <summary>
    /// <c>&lt;home&gt;/.zcode/v2/tasks-index.sqlite</c>.
    /// Deliberately rooted at <see cref="HomeDir"/> (not <see cref="ZCodeHome"/>) for exact Rust parity.
    /// </summary>
    public string TasksIndexDbPath => Path.Combine(HomeDir, ".zcode", "v2", "tasks-index.sqlite");

    public string SettingsPath => Path.Combine(HomeDir, ".zcode", "v2", "setting.json");
    public string ProviderConfigPath => Path.Combine(HomeDir, ".zcode", "v2", "provider_config.json");
    public string UserInstructionsPath => Path.Combine(HomeDir, ".zcode", "AGENTS.md");
    public string ProjectIconsPath => Path.Combine(ZCodeHome, "project-icons.json");
    public string ModelLabelsPath => Path.Combine(ZCodeHome, "avalonia-model-labels.json");
    public string CheckpointsDir => Path.Combine(HomeDir, ".zcode", "v2", "checkpoints");
    public string CrashReportsDir => Path.Combine(HomeDir, ".zcode", "gui-crashes");
    public string DiagnosticsDir => Path.Combine(HomeDir, ".zcode", "diagnostics");

    public static string ResolveHomeDir()
    {
        var portableDir = PortableRuntime.GetActivePortableDir();
        if (portableDir is not null) return portableDir;

        if (OperatingSystem.IsWindows())
        {
            var profile = NonEmptyEnv("USERPROFILE");
            if (profile is not null) return profile;

            var drive = NonEmptyEnv("HOMEDRIVE");
            var path = NonEmptyEnv("HOMEPATH");
            if (drive is not null && path is not null) return drive + path;

            var home = NonEmptyEnv("HOME");
            if (home is not null) return home;
        }
        else
        {
            var home = NonEmptyEnv("HOME");
            if (home is not null) return home;

            var drive = NonEmptyEnv("HOMEDRIVE");
            var path = NonEmptyEnv("HOMEPATH");
            if (drive is not null && path is not null) return drive + path;
        }

        return ".";
    }

    public static string ResolveZCodeHome(string homeDir, string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
            return explicitOverride;
        var env = NonEmptyEnv("ZCODE_HOME");
        return env ?? Path.Combine(homeDir, ".zcode");
    }

    public static string ResolveStateDir(string? homeDir = null)
    {
        var envOverride = NonEmptyEnv("ZCODE_GUI_STATE_DIR");
        if (envOverride is not null)
            return envOverride;

        var home = string.IsNullOrWhiteSpace(homeDir) ? ResolveHomeDir() : homeDir;

        if (OperatingSystem.IsWindows())
        {
            var appData = NonEmptyEnv("APPDATA");
            return appData is not null
                ? Path.Combine(appData, "zcode-gui")
                : Path.Combine(home, "AppData", "Roaming", "zcode-gui");
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(home, "Library", "Application Support", "zcode-gui");
        }

        var xdg = NonEmptyEnv("XDG_STATE_HOME");
        return xdg is not null
            ? Path.Combine(xdg, "zcode-gui")
            : Path.Combine(home, ".local", "state", "zcode-gui");
    }

    public static string FoldWindowsSeparators(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;

        if (OperatingSystem.IsWindows())
            return path.Replace('\\', '/');

        bool looksWindows = path.StartsWith(@"\\", StringComparison.Ordinal)
            || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'));
        return looksWindows ? path.Replace('\\', '/') : path;
    }

    public static string Normalize(string path)
    {
        var folded = FoldWindowsSeparators(path);
        if (folded.StartsWith("//?/", StringComparison.Ordinal))
        {
            var rest = folded[4..];
            if (rest.StartsWith("UNC/", StringComparison.OrdinalIgnoreCase))
            {
                return "//" + rest[4..];
            }

            if (rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':')
            {
                return rest;
            }
        }

        return folded;
    }

    public static bool SamePath(string left, string right)
    {
        var a = TrimTrailingSlash(Normalize(left));
        var b = TrimTrailingSlash(Normalize(right));
        return OperatingSystem.IsWindows()
            ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            : string.Equals(a, b, StringComparison.Ordinal);
    }

    public static bool PathWithin(string workspace, string root)
    {
        var ws = TrimTrailingSlash(FoldWindowsSeparators(workspace));
        var rt = TrimTrailingSlash(FoldWindowsSeparators(root));
        if (OperatingSystem.IsWindows())
        {
            ws = ws.ToLowerInvariant();
            rt = rt.ToLowerInvariant();
        }

        if (rt == "/")
            return ws.StartsWith('/');

        return ws == rt || (ws.Length > rt.Length && ws.StartsWith(rt, StringComparison.Ordinal) && ws[rt.Length] == '/');
    }

    /// <summary>
    /// Discovers the ZCode agent entrypoint following <c>agent.rs</c> + <c>wininstall.rs</c> precedence:
    /// 1. <c>ZCODE_AGENT_ENTRY</c>;
    /// 2. Bundled agent next to the current executable (<c>agent/zcode-agent[.exe]</c>, etc.);
    /// 3. Official Windows install (<c>ZCODE_INSTALL_DIR</c>, standard install dirs, PATH, <c>~/.zcode/*/agents/glm</c>);
    /// 4. Latest <c>&lt;home&gt;/.zcode/server/releases/*/runtime/zcode.cjs</c>.
    /// </summary>
    public DiscoveredAgent? DiscoverAgent(string? baseDirectory = null)
    {
        // 1. Explicit ZCODE_AGENT_ENTRY override
        var envEntry = NonEmptyEnv("ZCODE_AGENT_ENTRY");
        if (envEntry is not null && File.Exists(envEntry))
        {
            var full = Path.GetFullPath(envEntry);
            var entryDir = Path.GetDirectoryName(full);
            var builtin = entryDir is not null ? FindBuiltinProviderConfig(entryDir) : null;
            return BuildDiscoveredAgent(full, appExe: null, builtinConfig: builtin);
        }

        // 2. Bundled agent beside the current executable
        var exeDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        var nativeName = OperatingSystem.IsWindows() ? "zcode-agent.exe" : "zcode-agent";
        string[] bundledCandidates =
        [
            Path.Combine(exeDir, "agent", nativeName),
            Path.Combine(exeDir, nativeName),
            Path.Combine(exeDir, "resources", "agent", nativeName),
        ];
        foreach (var candidate in bundledCandidates)
        {
            if (File.Exists(candidate))
            {
                var full = Path.GetFullPath(candidate);
                var agentDir = Path.GetDirectoryName(full);
                var builtin = (agentDir is not null ? FindBuiltinProviderConfig(agentDir) : null)
                              ?? FindBuiltinProviderConfig(exeDir);
                return new DiscoveredAgent(full, AgentEntryKind.NativeExe, BuiltinProviderConfigPath: builtin);
            }
        }

        // 3. Official install / agent-only directories
        var installed = DiscoverInstallAgent();
        if (installed is not null)
        {
            return installed;
        }

        // 4. Latest <home>/.zcode/server/releases/*/runtime/zcode.cjs (also check host OS profile read-only in portable slim mode)
        var releaseRoots = new List<string> { Path.Combine(HomeDir, ".zcode", "server", "releases") };
        var osProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(osProfile) && !SamePath(osProfile, HomeDir))
        {
            releaseRoots.Add(Path.Combine(osProfile, ".zcode", "server", "releases"));
        }

        string? newestPath = null;
        DateTime newestWrite = DateTime.MinValue;
        foreach (var releasesDir in releaseRoots)
        {
            if (!Directory.Exists(releasesDir)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(releasesDir))
                {
                    var candidate = Path.Combine(dir, "runtime", "zcode.cjs");
                    if (!File.Exists(candidate)) continue;
                    var modified = File.GetLastWriteTimeUtc(candidate);
                    if (newestPath is null || modified > newestWrite)
                    {
                        newestPath = candidate;
                        newestWrite = modified;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible release directories.
            }
        }

        if (newestPath is not null)
        {
            var full = Path.GetFullPath(newestPath);
            var runtimeDir = Path.GetDirectoryName(full);
            var releaseDir = runtimeDir is not null ? Path.GetDirectoryName(runtimeDir) : null;
            var builtin = (runtimeDir is not null ? FindBuiltinProviderConfig(runtimeDir) : null)
                          ?? (releaseDir is not null ? FindBuiltinProviderConfig(releaseDir) : null);
            return BuildDiscoveredAgent(full, appExe: null, builtinConfig: builtin);
        }

        return null;
    }

    /// <summary>
    /// Locates the official agent's <c>zcode-builtin.json</c> rule catalog (if available locally).
    /// </summary>
    public string? DiscoverBuiltinProviderConfig(string? baseDirectory = null)
    {
        var envBuiltin = NonEmptyEnv("ZCODE_BUILTIN_PROVIDER_CONFIG");
        if (envBuiltin is not null && File.Exists(envBuiltin))
            return Path.GetFullPath(envBuiltin);

        var discovered = DiscoverAgent(baseDirectory)?.BuiltinProviderConfigPath;
        if (!string.IsNullOrWhiteSpace(discovered) && File.Exists(discovered))
            return discovered;

        var exeDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        var probeDirs = new List<string>
        {
            Path.Combine(exeDir, "agent"),
            exeDir,
            Path.Combine(exeDir, "resources"),
            ZCodeHome,
            Path.Combine(HomeDir, ".zcode"),
        };
        var osProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(osProfile) && !SamePath(osProfile, HomeDir))
        {
            probeDirs.Add(Path.Combine(osProfile, ".zcode"));
        }
        foreach (var dir in probeDirs)
        {
            var found = FindBuiltinProviderConfig(dir);
            if (found is not null) return found;
        }

        return null;
    }

    private DiscoveredAgent? DiscoverInstallAgent()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();

        void AddCandidate(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var trimmed = dir.Trim();
            if (seen.Add(trimmed) && Directory.Exists(trimmed))
                candidates.Add(trimmed);
        }

        AddCandidate(NonEmptyEnv("ZCODE_INSTALL_DIR"));

        if (OperatingSystem.IsWindows())
        {
            var localAppData = NonEmptyEnv("LOCALAPPDATA");
            if (localAppData is not null)
            {
                AddCandidate(Path.Combine(localAppData, "Programs", "ZCode"));
                AddCandidate(Path.Combine(localAppData, "Programs", "zcode"));
                AddCandidate(Path.Combine(localAppData, "ZCode"));
            }

            var pf = NonEmptyEnv("ProgramFiles");
            if (pf is not null) AddCandidate(Path.Combine(pf, "ZCode"));

            var pf64 = NonEmptyEnv("ProgramW6432");
            if (pf64 is not null) AddCandidate(Path.Combine(pf64, "ZCode"));

            var pf86 = NonEmptyEnv("ProgramFiles(x86)");
            if (pf86 is not null) AddCandidate(Path.Combine(pf86, "ZCode"));

            var pathVar = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathVar))
            {
                foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = dir.Trim();
                    if (File.Exists(Path.Combine(trimmed, "ZCode.exe"))
                        || File.Exists(Path.Combine(trimmed, "zcode.exe")))
                    {
                        AddCandidate(trimmed);
                    }
                }
            }
        }

        AddCandidate(Path.Combine(HomeDir, ".zcode", "server", "agents", "glm"));
        AddCandidate(Path.Combine(HomeDir, ".zcode", "agents", "glm"));

        foreach (var dir in candidates)
        {
            var inspected = InspectInstallDir(dir);
            if (inspected is not null)
                return inspected;
        }

        return null;
    }

    private static DiscoveredAgent? InspectInstallDir(string dir)
    {
        var (appDir, resourcesDir) = NormalizeInstallLayout(dir);
        if (resourcesDir is null) return null;

        string? appExe = null;
        if (appDir is not null)
        {
            foreach (var name in new[] { "ZCode.exe", "zcode.exe", "ZCode GUI.exe" })
            {
                var p = Path.Combine(appDir, name);
                if (File.Exists(p))
                {
                    appExe = p;
                    break;
                }
            }
        }

        (string Path, AgentEntryKind Kind)? found = FindAgentInResources(resourcesDir);
        if (found is null) return null;

        var builtinConfig = FindBuiltinProviderConfig(resourcesDir);
        return BuildDiscoveredAgent(found.Value.Path, appExe, builtinConfig, found.Value.Kind);
    }

    private static (string? AppDir, string? ResourcesDir) NormalizeInstallLayout(string dir)
    {
        var name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.Equals(name, "resources", StringComparison.OrdinalIgnoreCase))
            return (Path.GetDirectoryName(dir), dir);

        var subResources = Path.Combine(dir, "resources");
        if (Directory.Exists(subResources))
            return (dir, subResources);

        if (string.Equals(name, "glm", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(dir);
            var grandParent = parent is not null ? Path.GetDirectoryName(parent) : null;
            return (grandParent ?? parent, parent);
        }

        if (Directory.Exists(Path.Combine(dir, "glm")))
        {
            var parent = Path.GetDirectoryName(dir);
            var grandParent = parent is not null ? Path.GetDirectoryName(parent) : null;
            return (grandParent ?? dir, dir);
        }

        return (dir, dir);
    }

    private static (string Path, AgentEntryKind Kind)? FindAgentInResources(string resourcesDir)
    {
        (string Rel, AgentEntryKind Kind)[] fixedOrder =
        [
            (Path.Combine("glm", "zcode-agent.exe"), AgentEntryKind.NativeExe),
            (Path.Combine("glm", "zcode.cjs"), AgentEntryKind.NodeBundle),
            (Path.Combine("glm", "zcode-agent"), AgentEntryKind.NativeExe),
            (Path.Combine("agents", "glm", "zcode-agent.exe"), AgentEntryKind.NativeExe),
            (Path.Combine("bundled-agents", "win32-x64", "glm", "zcode-agent.exe"), AgentEntryKind.NativeExe),
            (Path.Combine("bundled-agents", "win32-x64", "glm", "zcode.cjs"), AgentEntryKind.NodeBundle),
        ];

        foreach (var (rel, kind) in fixedOrder)
        {
            var p = Path.Combine(resourcesDir, rel);
            if (File.Exists(p))
                return (Path.GetFullPath(p), kind);
        }

        return null;
    }

    private static string? FindBuiltinProviderConfig(string resourcesDir)
    {
        string[] fixedOrder =
        [
            Path.Combine(resourcesDir, "config", "provider", "zcode-builtin.json"),
            Path.Combine(resourcesDir, "glm", "provider", "zcode-builtin.json"),
            Path.Combine(resourcesDir, "provider", "zcode-builtin.json"),
        ];

        foreach (var p in fixedOrder)
        {
            if (File.Exists(p))
                return Path.GetFullPath(p);
        }

        return null;
    }

    private static DiscoveredAgent BuildDiscoveredAgent(
        string entryPath,
        string? appExe,
        string? builtinConfig,
        AgentEntryKind? explicitKind = null)
    {
        var ext = Path.GetExtension(entryPath);
        var kind = explicitKind ?? (ext is ".cjs" or ".js" or ".mjs"
            ? AgentEntryKind.NodeBundle
            : AgentEntryKind.NativeExe);

        if (kind == AgentEntryKind.NativeExe)
        {
            return new DiscoveredAgent(entryPath, kind, BuiltinProviderConfigPath: builtinConfig);
        }

        // Resolve Node runtime for JS/CJS bundles
        var envNode = NonEmptyEnv("ZCODE_AGENT_NODE");
        if (envNode is not null)
        {
            var electronEnv = NonEmptyEnv("ZCODE_AGENT_ELECTRON");
            bool asElectron = string.Equals(electronEnv, "1", StringComparison.Ordinal)
                || string.Equals(electronEnv, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(envNode), "zcode.exe", StringComparison.OrdinalIgnoreCase);
            return new DiscoveredAgent(entryPath, kind, envNode, asElectron, builtinConfig);
        }

        if (appExe is not null)
        {
            return new DiscoveredAgent(entryPath, kind, appExe, ElectronAsNode: true, builtinConfig);
        }

        var entryDir = Path.GetDirectoryName(entryPath);
        if (entryDir is not null)
        {
            var probe = entryDir;
            for (int depth = 0; depth < 4 && probe is not null; depth++)
            {
                foreach (var name in new[] { "ZCode.exe", "zcode.exe", "ZCode GUI.exe" })
                {
                    var p = Path.Combine(probe, name);
                    if (File.Exists(p))
                        return new DiscoveredAgent(entryPath, kind, p, ElectronAsNode: true, builtinConfig);
                }
                probe = Path.GetDirectoryName(probe);
            }

            string[] localNodes =
            [
                Path.Combine(entryDir, "node-runtime", OperatingSystem.IsWindows() ? "node.exe" : "node"),
                Path.Combine(entryDir, OperatingSystem.IsWindows() ? "node.exe" : "node"),
            ];
            foreach (var n in localNodes)
            {
                if (File.Exists(n))
                    return new DiscoveredAgent(entryPath, kind, n, ElectronAsNode: false, builtinConfig);
            }
        }

        var nodeOnPath = FindOnPath(OperatingSystem.IsWindows() ? "node.exe" : "node");
        return new DiscoveredAgent(entryPath, kind, nodeOnPath, ElectronAsNode: false, builtinConfig);
    }

    public static string? FindOnPath(string fileName)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar)) return null;

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
                // Ignore malformed PATH entries.
            }
        }

        return null;
    }

    private static string TrimTrailingSlash(string path)
    {
        if (path.Length <= 1) return path;
        return path.TrimEnd('/');
    }

    private static string? NonEmptyEnv(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }
}
