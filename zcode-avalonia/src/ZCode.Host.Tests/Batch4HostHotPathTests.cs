using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;
using ZCode.Host.Host;
using ZCode.Host.Storage;
using ZCode.Host.SystemIo;

namespace ZCode.Host.Tests;

/// <summary>
/// Batch 4 §4: the zero-copy fast path of <c>PtyManager.DecodeUtf8Streaming</c> must decode ASCII
/// straight from the read buffer while splitting 2/3/4-byte sequences across reads exactly like the
/// old pending-buffer path.
/// </summary>
public sealed class PtyUtf8StreamingTests
{
    private static string Decode(ref List<byte> pending, string incoming, bool flush = false) =>
        PtyManager.DecodeUtf8Streaming(ref pending, Encoding.UTF8.GetBytes(incoming), flush);

    private static string DecodeBytes(ref List<byte> pending, params byte[] incoming) =>
        PtyManager.DecodeUtf8Streaming(ref pending, incoming, flush: false);

    [Fact]
    public void Ascii_fast_path_decodes_directly_and_keeps_pending_empty()
    {
        var pending = new List<byte>();
        var text = Decode(ref pending, "plain ascii prompt$ ");

        Assert.Equal("plain ascii prompt$ ", text);
        Assert.Empty(pending);
    }

    [Fact]
    public void Complete_multibyte_text_decodes_without_touching_pending()
    {
        var pending = new List<byte>();
        Assert.Equal("中文 emoji 🎉", Decode(ref pending, "中文 emoji 🎉"));
        Assert.Empty(pending);
    }

    [Fact]
    public void Split_three_byte_cjk_across_reads_fast_path()
    {
        var bytes = Encoding.UTF8.GetBytes("ab中cd");
        Assert.Equal(3, Encoding.UTF8.GetByteCount("中"));

        var pending = new List<byte>();
        // "ab" + first byte of 中
        Assert.Equal("ab", DecodeBytes(ref pending, bytes[0], bytes[1], bytes[2]));
        Assert.Single(pending);

        // second byte of 中 (still incomplete)
        Assert.Equal(string.Empty, DecodeBytes(ref pending, bytes[3]));
        Assert.Equal(2, pending.Count);

        // third byte completes 中, then "cd" follows
        Assert.Equal("中cd", DecodeBytes(ref pending, bytes[4], bytes[5], bytes[6]));
        Assert.Empty(pending);
    }

    [Fact]
    public void Split_four_byte_emoji_across_reads_fast_path()
    {
        var bytes = Encoding.UTF8.GetBytes("x🎉y");
        Assert.Equal(4, Encoding.UTF8.GetByteCount("🎉"));

        var pending = new List<byte>();
        Assert.Equal("x", DecodeBytes(ref pending, bytes[0], bytes[1]));
        Assert.Single(pending);
        Assert.Equal(string.Empty, DecodeBytes(ref pending, bytes[2], bytes[3]));
        Assert.Equal(3, pending.Count);
        Assert.Equal("🎉", DecodeBytes(ref pending, bytes[4]));
        Assert.Empty(pending);
        Assert.Equal("y", DecodeBytes(ref pending, bytes[5]));
    }

    [Fact]
    public void Trailing_incomplete_bytes_survive_until_the_next_read()
    {
        var pending = new List<byte>();
        var full = Encoding.UTF8.GetBytes("hello 中");

        // Feed everything except the last two bytes of the 3-byte sequence.
        var text = PtyManager.DecodeUtf8Streaming(ref pending, full.AsSpan(0, full.Length - 2), flush: false);
        Assert.Equal("hello ", text);
        Assert.Single(pending); // the last byte (B8) stays queued for the pending path

        // The next read completes the character (pending path).
        var rest = PtyManager.DecodeUtf8Streaming(ref pending, full.AsSpan(full.Length - 2), flush: false);
        Assert.Equal("中", rest);
        Assert.Empty(pending);
    }

    [Fact]
    public void Long_ascii_run_ending_mid_sequence_decodes_the_prefix()
    {
        var pending = new List<byte>();
        var body = new StringBuilder();
        for (var i = 0; i < 4096; i++) body.Append((char)('a' + (i % 26)));
        body.Append('中');
        var full = Encoding.UTF8.GetBytes(body.ToString());

        var text = PtyManager.DecodeUtf8Streaming(ref pending, full.AsSpan(0, full.Length - 1), flush: false);
        Assert.Equal(body.Length - 1, text.Length);
        Assert.Equal(2, pending.Count); // E4 B8 (the partial 中) is kept for the next read
        Assert.Equal('n', text[^1]); // 4096 % 26 sequence stops on 'n'

        var tail = PtyManager.DecodeUtf8Streaming(ref pending, full.AsSpan(full.Length - 1), flush: false);
        Assert.Equal("中", tail);
        Assert.Empty(pending);
    }

    [Fact]
    public void Flush_emits_a_dangling_partial_sequence()
    {
        var bytes = Encoding.UTF8.GetBytes("中");
        var pending = new List<byte>();
        Assert.Equal(string.Empty, PtyManager.DecodeUtf8Streaming(ref pending, bytes.AsSpan(0, 1), flush: false));
        Assert.Single(pending); // only the first byte of 中 (E4) is available

        var tail = PtyManager.DecodeUtf8Streaming(ref pending, ReadOnlySpan<byte>.Empty, flush: true);
        Assert.Equal("\uFFFD", tail); // replacement char, exactly like the old implementation
        Assert.Empty(pending);
    }

    [Fact]
    public void Continuation_byte_at_the_scan_edge_does_not_hide_a_partial_lead()
    {
        // `E4 B8` (partial 中) is kept, then completed by its final byte on the next read.
        var pending = new List<byte>();
        var cjk = Encoding.UTF8.GetBytes("中");
        Assert.Equal(string.Empty, PtyManager.DecodeUtf8Streaming(ref pending, cjk.AsSpan(0, 2), flush: false));
        Assert.Equal(2, pending.Count); // E4 B8 (the partial 中) is kept for the next read
        Assert.Equal("中", PtyManager.DecodeUtf8Streaming(ref pending, cjk.AsSpan(2), flush: false));
        Assert.Empty(pending);

        // A 3-byte buffer that mixes a completed 2-byte char and a partial 3-byte lead must keep the tail.
        var mixed = new List<byte>();
        var data = Encoding.UTF8.GetBytes("é中"); // C3 A9 E4 B8 AD
        Assert.Equal("é", PtyManager.DecodeUtf8Streaming(ref mixed, data.AsSpan(0, 3), flush: false));
        Assert.Single(mixed);
        Assert.Equal("中", PtyManager.DecodeUtf8Streaming(ref mixed, data.AsSpan(3), flush: false));
        Assert.Empty(mixed);
    }
}

/// <summary>
/// Batch 4 §5: <see cref="HostDatabase.Open"/> initializes the schema once and re-initializes it
/// when the database file disappears (test cleanup, manual profile purge).
/// </summary>
public sealed class HostDatabaseInitTests : IDisposable
{
    private readonly string _home;

    public HostDatabaseInitTests()
    {
        _home = Path.Combine(Path.GetTempPath(), $"zcode-b4-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_home);
    }

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch { }
    }

    private HostDatabase NewDb() =>
        new(new ZCodePaths(homeDir: _home, zcodeHomeOverride: Path.Combine(_home, ".zcode")));

    private static HashSet<string> TableColumns(SqliteConnection conn, string table)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) columns.Add(reader.GetString(1));
        return columns;
    }

    private static long CountRows(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void Repeated_open_keeps_the_schema_and_local_host_row()
    {
        var db = NewDb();
        Assert.False(File.Exists(db.DbPath));

        for (var i = 0; i < 25; i++)
        {
            using var conn = db.Open();
            Assert.True(File.Exists(db.DbPath));
            Assert.Equal(1, CountRows(conn, "SELECT COUNT(1) FROM hosts WHERE host_id='local';"));
            Assert.Equal(1, CountRows(conn, "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='tasks';"));
            // busy_timeout is per-connection: it must be set on every opened connection.
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout;";
            Assert.Equal(5000L, Convert.ToInt64(pragma.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void Deleting_the_db_file_recreates_the_schema_on_the_next_open()
    {
        var db = NewDb();
        using (var conn = db.Open())
        {
            Assert.Equal(1, CountRows(conn, "SELECT COUNT(1) FROM hosts;"));
        }

        File.Delete(db.DbPath);
        Assert.False(File.Exists(db.DbPath));

        using var reopened = db.Open();
        Assert.True(File.Exists(db.DbPath));
        Assert.Equal(1, CountRows(reopened, "SELECT COUNT(1) FROM hosts WHERE host_id='local';"));
        Assert.Equal(1, CountRows(reopened, "SELECT COUNT(1) FROM sqlite_master WHERE type='table' AND name='automations';"));
        // Extra migrations still applied on the fresh file.
        var columns = TableColumns(reopened, "tasks");
        Assert.Contains("project_id", columns);
        Assert.Contains("searchable_text", columns);
    }

    [Fact]
    public void Deleting_the_whole_profile_dir_recreates_it()
    {
        var db = NewDb();
        using (db.Open())
        {
        }

        Directory.Delete(_home, recursive: true);

        using var conn = db.Open();
        Assert.True(File.Exists(db.DbPath));
        Assert.Equal(1, CountRows(conn, "SELECT COUNT(1) FROM hosts WHERE host_id='local';"));
    }

    [Fact]
    public void Two_instances_share_one_initialized_file()
    {
        var first = NewDb();
        using var a = first.Open();
        var second = NewDb();
        using var b = second.Open();

        Assert.Equal(1, CountRows(b, "SELECT COUNT(1) FROM hosts WHERE host_id='local';"));
        Assert.Equal(
            CountRows(a, "SELECT COUNT(1) FROM sqlite_master;"),
            CountRows(b, "SELECT COUNT(1) FROM sqlite_master;"));
    }
}
