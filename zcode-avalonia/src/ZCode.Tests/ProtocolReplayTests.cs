using System.Text;
using ZCode.Domain.Models;
using ZCode.Services;
using ZCode.Services.Replay;
using Xunit;

namespace ZCode.Tests;

public sealed class ProtocolReplayTests
{
    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public async Task Replays_recorded_snapshot_deltas_and_interaction_roundtrip()
    {
        await using var transport = ReplayHostTransport.FromFile(
            FixturePath("session-stream.ndjson"),
            new ReplayOptions { ReplayImmediately = true });

        var logger = new CapturingLogger();
        await using var client = new ZCode.Rpc.RpcClient(transport, logger);
        var sessions = new RpcSessionService(client, logger);
        var interactions = new RpcInteractionService(client, logger);

        var deltas = new List<TranscriptDelta>();
        var rows = new List<TranscriptRow>();
        var snapshot = new TaskCompletionSource<SessionSnapshot>();
        var prompt = new TaskCompletionSource<PermissionRequest>();
        var resolved = new TaskCompletionSource<InteractionResolution>();

        sessions.DeltaReceived += d =>
        {
            lock (deltas) deltas.Add(d);
        };
        sessions.RowReceived += row =>
        {
            lock (rows) rows.Add(row);
        };
        sessions.SnapshotReceived += s => snapshot.TrySetResult(s);
        sessions.TitleChanged += (_, title) => { };
        interactions.Requested += r => prompt.TrySetResult(r);
        interactions.Resolved += r => resolved.TrySetResult(r);

        await client.StartAsync();

        // Snapshot: first-open history (the client renders this instead of a blank transcript).
        SessionSnapshot state;
        try
        {
            state = await snapshot.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            Assert.Fail("no snapshot; logs:\n" + string.Join("\n", logger.Lines));
            throw;
        }

        Assert.Equal("sess_x", state.SessionId);
        Assert.Equal("log-1", state.LogEpoch);
        Assert.Single(state.Items);
        Assert.Equal("你好", state.Items[0].Text);
        Assert.Equal("e2e-mock/mock-model", state.Model);

        // Deltas: v4 ops are adapted to part-level events the ViewModel understands.
        // TurnStart/TurnEnd come from the later `state.updated` frame, and the final text row is
        // emitted by the same trailing frame. Waiting only for the part count let slower runners
        // snapshot before the turn boundary arrived (Windows CI failed on the TurnEnd Contains).
        await WaitUntilAsync(() =>
        {
            lock (deltas)
            {
                return deltas.Count(d => d.Kind == TranscriptDeltaKind.PartDelta) >= 3
                       && deltas.Any(d => d.Kind == TranscriptDeltaKind.TurnEnd);
            }
        }, TimeSpan.FromSeconds(5));

        TranscriptDelta[] deltaSnapshot;
        lock (deltas) deltaSnapshot = deltas.ToArray();
        Assert.Equal("你好，世界", string.Concat(
            deltaSnapshot.Where(d => d.Kind == TranscriptDeltaKind.PartDelta).Select(d => d.Delta)));
        Assert.Contains(deltaSnapshot, d => d.Kind == TranscriptDeltaKind.TurnStart);
        Assert.Contains(deltaSnapshot, d => d.Kind == TranscriptDeltaKind.TurnEnd);
        Assert.All(deltaSnapshot, d => Assert.Equal("sess_x", d.SessionId));

        await WaitUntilAsync(() =>
        {
            lock (rows) return rows.Any(r => r.Kind == "text" && r.IsFinal);
        }, TimeSpan.FromSeconds(5));

        TranscriptRow[] rowSnapshot;
        lock (rows) rowSnapshot = rows.ToArray();
        Assert.Contains(rowSnapshot, r => r.Kind == "text" && r.IsFinal && r.Text == "你好，世界");

        var request = await prompt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("perm_77", request.InteractionId);
        Assert.Equal("perm_77", request.Id);
        Assert.Equal(PermissionKind.Permission, request.Kind);
        Assert.Equal("允许一次", request.Options[0].Label);

        var resolution = await resolved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("perm_77", resolution.InteractionId);
        Assert.Equal("allow_once", resolution.Decision);

        sessions.Dispose();
        interactions.Dispose();
    }

    [Fact]
    public async Task Parses_rowsRange_response_from_recorded_frame()
    {
        await using var transport = ReplayHostTransport.FromFile(FixturePath("session-messages.ndjson"));
        await using var client = new ZCode.Rpc.RpcClient(transport);
        var sessions = new RpcSessionService(client);

        var page = await sessions.LoadRowsAsync("sess_x", beforeRowId: 800, limit: 2);

        Assert.Equal(800, page.RowsRange.Start);
        Assert.Equal(2, page.RowsRange.Count);
        Assert.Equal(1000, page.TotalRows);
        Assert.True(page.HasMoreBefore);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal(TranscriptRole.User, page.Items[0].Role);
        Assert.Equal("第八百行", page.Items[0].Text);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1798024000000), page.Items[0].CreatedAt);
        Assert.Contains("\"beforeRowId\":800", transport.SentFrames[0]);
        Assert.Contains("session.rowsRange", transport.SentFrames[0]);

        sessions.Dispose();
    }

    [Fact]
    public async Task Tail_page_omits_beforeRowId()
    {
        await using var transport = ReplayHostTransport.FromFile(FixturePath("session-messages.ndjson"));
        await using var client = new ZCode.Rpc.RpcClient(transport);
        var sessions = new RpcSessionService(client);

        await sessions.LoadRowsAsync("sess_x", beforeRowId: null, limit: 200);
        Assert.DoesNotContain("beforeRowId", transport.SentFrames[0]);
        Assert.Contains("\"limit\":200", transport.SentFrames[0]);

        sessions.Dispose();
    }

    [Fact]
    public async Task Replay_transport_captures_outgoing_frames()
    {
        await using var transport = ReplayHostTransport.FromFile(FixturePath("session-messages.ndjson"));
        await using var client = new ZCode.Rpc.RpcClient(transport);
        await client.StartAsync();

        await client.RequestRawAsync("session.rowsRange", null, TimeSpan.FromSeconds(5));
        Assert.Single(transport.SentFrames);
        Assert.Contains("session.rowsRange", transport.SentFrames[0]);
        Assert.False(string.IsNullOrEmpty(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(transport.SentFrames[0]))));
    }

    internal sealed class CapturingLogger : ZCode.Rpc.IRpcLogger
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lines) return _lines.ToArray();
            }
        }

        public void Log(ZCode.Rpc.RpcLogLevel level, string message, Exception? error = null)
        {
            lock (_lines) _lines.Add($"{level}: {message}{(error is null ? "" : " | " + error)}");
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }

        Assert.Fail("condition was not met within " + timeout);
    }
}
