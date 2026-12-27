using Xunit;
using ZCode.Domain.Platform;
using ZCode.Host.Host;

namespace ZCode.Host.Tests;

public sealed class PortableModeTests : IDisposable
{
    private readonly string _tempRoot;

    public PortableModeTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "zcode-portable-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); }
        catch { /* temp cleanup best-effort */ }
    }

    [Fact]
    public void Without_marker_or_flag_portable_mode_stays_inactive()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = PortableRuntime.Initialize(
            args: [],
            baseDirectory: _tempRoot,
            getEnv: k => env.TryGetValue(k, out var v) ? v : null,
            setEnv: (k, v) => env[k] = v);

        Assert.False(result.IsPortable);
        Assert.Empty(env);
    }

    [Fact]
    public void Portable_flag_file_redirects_all_profile_and_state_directories_into_app_data()
    {
        File.WriteAllText(Path.Combine(_tempRoot, PortableRuntime.PortableFlagFileName), "portable");
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var result = PortableRuntime.Initialize(
            args: [],
            baseDirectory: _tempRoot,
            getEnv: k => env.TryGetValue(k, out var v) ? v : null,
            setEnv: (k, v) => env[k] = v);

        var expectedData = Path.GetFullPath(Path.Combine(_tempRoot, "data"));
        var expectedZCodeHome = Path.Combine(expectedData, ".zcode");
        var expectedState = Path.Combine(expectedData, "state");

        Assert.True(result.IsPortable);
        Assert.Equal(expectedData, result.DataRoot);
        Assert.Equal(expectedZCodeHome, result.ZCodeHome);
        Assert.Equal(expectedState, result.StateDir);
        Assert.Equal(expectedData, env[PortableRuntime.PortableDirEnvVar]);
        Assert.Equal(expectedZCodeHome, env["ZCODE_HOME"]);
        Assert.Equal(expectedState, env["ZCODE_GUI_STATE_DIR"]);
        Assert.True(Directory.Exists(expectedZCodeHome));
        Assert.True(Directory.Exists(expectedState));
        Assert.True(Directory.Exists(result.InstanceDir!));
    }

    [Fact]
    public void Cli_flag_and_env_toggle_activate_portable_mode_and_ZCodePaths_honors_it()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Assert.True(PortableRuntime.ShouldActivate(["--portable"], _tempRoot, _ => null));
        Assert.True(PortableRuntime.ShouldActivate([], _tempRoot, k => k == PortableRuntime.PortableToggleEnvVar ? "1" : null));

        var prevPortable = Environment.GetEnvironmentVariable(PortableRuntime.PortableDirEnvVar);
        var prevZCodeHome = Environment.GetEnvironmentVariable("ZCODE_HOME");
        var prevStateDir = Environment.GetEnvironmentVariable("ZCODE_GUI_STATE_DIR");
        try
        {
            var dataDir = Path.Combine(_tempRoot, "data");
            var zcodeHome = Path.Combine(dataDir, ".zcode");
            Environment.SetEnvironmentVariable(PortableRuntime.PortableDirEnvVar, dataDir);
            Environment.SetEnvironmentVariable("ZCODE_HOME", zcodeHome);
            Environment.SetEnvironmentVariable("ZCODE_GUI_STATE_DIR", Path.Combine(dataDir, "state"));

            var paths = new ZCodePaths();
            Assert.Equal(dataDir, paths.HomeDir);
            Assert.Equal(zcodeHome, paths.ZCodeHome);
            Assert.Equal(Path.Combine(dataDir, ".zcode", "v2", "tasks-index.sqlite"), paths.TasksIndexDbPath);
            Assert.Equal(Path.Combine(dataDir, ".zcode", "v2", "setting.json"), paths.SettingsPath);
            Assert.Equal(Path.Combine(dataDir, ".zcode", "v2", "provider_config.json"), paths.ProviderConfigPath);
            Assert.Equal(Path.Combine(zcodeHome, "project-icons.json"), paths.ProjectIconsPath);
            Assert.Equal(Path.Combine(dataDir, "state"), ZCodePaths.ResolveStateDir());
        }
        finally
        {
            Environment.SetEnvironmentVariable(PortableRuntime.PortableDirEnvVar, prevPortable);
            Environment.SetEnvironmentVariable("ZCODE_HOME", prevZCodeHome);
            Environment.SetEnvironmentVariable("ZCODE_GUI_STATE_DIR", prevStateDir);
        }
    }
}
