using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZCode.Host;
using ZCode.Host.Handlers;
using ZCode.Host.Host;
using ZCode.Host.Storage;
using ZCode.Host.SystemIo;
using Xunit;

namespace ZCode.Host.Tests;

/// <summary>
/// Adversarial Hardening Batch A host tests: ancestor symlink jail escape, truncated UTF-8 trimming,
/// crash report & embedded secret redaction, and 0-byte SQLite DB recovery.
/// </summary>
public sealed class HardeningBatchAHostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "zcode-harden-a-host-" + Guid.NewGuid().ToString("N"));

    public HardeningBatchAHostTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void FileSystemEngine_Read_rejects_symlinked_ancestor_escaping_workspace_and_trims_split_utf8()
    {
        var ws = Path.Combine(_root, "ws");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(ws);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "top-secret");

        var engine = new FileSystemEngine();

        // 1. Split UTF-8 truncation boundary (256 KB + 3-byte CJK char crossing the cap) must not yield U+FFFD.
        var bigPath = Path.Combine(ws, "cjk-big.txt");
        var pad = new string('a', FileSystemEngine.MaxTextReadBytes - 1);
        File.WriteAllBytes(bigPath, Encoding.UTF8.GetBytes(pad + "中文结尾"));
        var read = engine.Read(ws, "cjk-big.txt");
        Assert.True(read.Truncated);
        Assert.DoesNotContain('\uFFFD', read.Content);

        // 2. Symlinked ancestor directory escaping workspace root must be rejected (on platforms allowing symlink creation).
        var linkDir = Path.Combine(ws, "escape_link");
        try
        {
            Directory.CreateSymbolicLink(linkDir, outside);
        }
        catch (Exception)
        {
            return; // Unprivileged Windows without Developer Mode; verified on Linux CI.
        }

        Assert.True(GitEngine.HasEscapingAncestor(GitEngine.RealPathOrSelf(ws), Path.Combine(linkDir, "secret.txt")));
        Assert.Throws<HostRpcException>(() => engine.Read(ws, "escape_link/secret.txt"));
    }

    [Fact]
    public async Task DiagnosticsHandlers_redacts_embedded_secrets_and_crash_reports()
    {
        var home = Path.Combine(_root, "home");
        var paths = new ZCodePaths(home);
        Directory.CreateDirectory(paths.CrashReportsDir);

        var crashFile = Path.Combine(paths.CrashReportsDir, "crash-test.json");
        var rawCrash = new JsonObject
        {
            ["message"] = $"HTTP 401 at {home}/proj with bearer eyJhbGciOiJIUzI1NiJ9.payload and sk-secret12345678",
            ["token"] = "raw-secret-value",
        };
        File.WriteAllText(crashFile, rawCrash.ToJsonString());

        var bus = new HostEventBus();
        var dispatcher = new InProcessHostDispatcher(bus);
        var handlers = new DiagnosticsHandlers(paths, new SettingsStore(paths), bus);
        handlers.RegisterAll(dispatcher);

        // Verify case-insensitive embedded token redaction directly.
        var redacted = DiagnosticsHandlers.RedactText("Failed with bearer abcdefgh12345678 and sk-abcdefgh12345678");
        Assert.DoesNotContain("abcdefgh12345678", redacted, StringComparison.Ordinal);

        // Verify crash list & crash read both redact secrets and scrub home dir.
        var listResp = (await dispatcher.DispatchFrameAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"diagnostics.crashes","params":{}}"""),
            CancellationToken.None))!;
        var listText = Encoding.UTF8.GetString(listResp);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", listText, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-secret12345678", listText, StringComparison.Ordinal);

        var readResp = (await dispatcher.DispatchFrameAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"diagnostics.crashes","params":{"action":"read","file":"crash-test.json"}}"""),
            CancellationToken.None))!;
        var readText = Encoding.UTF8.GetString(readResp);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", readText, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-secret12345678", readText, StringComparison.Ordinal);
        Assert.DoesNotContain("raw-secret-value", readText, StringComparison.Ordinal);
    }

    [Fact]
    public void HostDatabase_Open_reinitializes_when_db_file_is_truncated_to_zero_bytes()
    {
        var paths = new ZCodePaths(Path.Combine(_root, "dbhome"));
        var db = new HostDatabase(paths);
        using (var c1 = db.Open()) { }

        // Truncate the existing DB file to 0 bytes (file still exists, schema gone).
        File.WriteAllBytes(db.DbPath, []);
        Assert.Equal(0, new FileInfo(db.DbPath).Length);

        using var c2 = db.Open();
        using var cmd = c2.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM hosts;";
        Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
