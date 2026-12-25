using System.Text;
using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using Xunit;

namespace ZCode.Tests;

public sealed class NdjsonFrameReaderTests
{
    private static async Task<List<string>> ReadAllAsync(string text, int maxBytes = 1024 * 1024, int chunkSize = 0)
    {
        using Stream stream = chunkSize > 0
            ? new ChunkedStream(Encoding.UTF8.GetBytes(text), chunkSize)
            : new MemoryStream(Encoding.UTF8.GetBytes(text));
        var frames = new List<string>();
        await foreach (var frame in NdjsonFrameReader.ReadAsync(stream, maxBytes))
        {
            frames.Add(Encoding.UTF8.GetString(frame));
        }

        return frames;
    }

    [Fact]
    public async Task Splits_on_newline_and_handles_crlf_and_blank_lines()
    {
        var frames = await ReadAllAsync("{\"a\":1}\r\n\n{\"b\":2}\n{\"c\":3}");
        Assert.Equal(3, frames.Count);
        Assert.Equal("{\"a\":1}", frames[0]);
        Assert.Equal("{\"b\":2}", frames[1]);
        Assert.Equal("{\"c\":3}", frames[2]);
    }

    [Fact]
    public async Task Reassembles_frames_split_across_reads()
    {
        var payload = "{\"jsonrpc\":\"2.0\",\"method\":\"evt.x\",\"params\":{\"text\":\"你好世界\"}}\n{\"id\":1}\n";
        var frames = await ReadAllAsync(payload, chunkSize: 7);
        Assert.Equal(2, frames.Count);
        Assert.Contains("你好世界", frames[0]);
        Assert.Equal("{\"id\":1}", frames[1]);
    }

    [Fact]
    public async Task Throws_when_frame_exceeds_limit()
    {
        var big = new string('x', 32_000);
        var text = "{\"p\":\"" + big + "\"}\n";
        await Assert.ThrowsAsync<TransportFrameTooLargeException>(async () =>
        {
            await foreach (var _ in NdjsonFrameReader.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), 4096))
            {
            }
        });
    }

    [Fact]
    public async Task Handles_multibyte_split_across_chunks()
    {
        var frames = await ReadAllAsync("{\"t\":\"中文\"}\n", chunkSize: 1);
        Assert.Single(frames);
        var doc = JsonDocument.Parse(frames[0]);
        Assert.Equal("中文", doc.RootElement.GetProperty("t").GetString());
    }

    [Fact]
    public void Source_generated_context_roundtrips_core_dtos()
    {
        var hello = new HelloParams
        {
            Client = new ClientInfo { Name = "test", Version = "1" },
            Capabilities = ["session.frames.v3"],
        };

        var json = ZCodeJson.Serialize(hello);
        Assert.Contains("\"zcode.domain/1\"", json);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("zcode.domain/1", doc.RootElement.GetProperty("protocol").GetString());
        Assert.Equal("session.frames.v3", doc.RootElement.GetProperty("capabilities")[0].GetString());

        var back = ZCodeJson.Deserialize<HelloParams>(json);
        Assert.NotNull(back);
        Assert.Equal("test", back!.Client.Name);
    }

    [Fact]
    public void Envelope_parses_notification_and_error()
    {
        const string notification = """{"jsonrpc":"2.0","method":"evt.agent.status","params":{"state":"ready","seq":7}}""";
        var n = ZCodeJson.Deserialize<RpcIncomingEnvelope>(notification);
        Assert.NotNull(n);
        Assert.True(n!.IsNotification);
        Assert.Equal("evt.agent.status", n.Method);
        Assert.Equal("ready", n.Params!.Value.GetProperty("state").GetString());

        const string error = """{"jsonrpc":"2.0","id":"9","error":{"code":-32010,"message":"agent not ready","data":{"code":"agent.starting","retryable":true,"retryAfterMs":800}}}""";
        var e = ZCodeJson.Deserialize<RpcIncomingEnvelope>(error);
        Assert.NotNull(e);
        Assert.True(e!.IsError);
        Assert.Equal(-32010, e.Error!.Code);
        Assert.Equal("agent.starting", e.Error.Data!.Code);
        Assert.True(e.Error.Data.Retryable);
        Assert.Equal("9", RpcId.ToKey(e.Id));
    }

    private sealed class ChunkedStream(byte[] data, int chunkSize) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int take = Math.Min(Math.Min(chunkSize, buffer.Length), data.Length - _position);
            if (take <= 0) return 0;
            data.AsSpan(_position, take).CopyTo(buffer);
            _position += take;
            return take;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
