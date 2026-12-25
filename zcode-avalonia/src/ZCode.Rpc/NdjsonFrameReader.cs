using System.Buffers;
using System.Runtime.CompilerServices;

namespace ZCode.Rpc;

/// <summary>
/// Incremental NDJSON reader: UTF-8, <c>\n</c> delimited, tolerant of <c>\r\n</c> and blank
/// keep-alive lines. Enforces the frame-size limit before the frame is handed to the parser.
/// </summary>
public static class NdjsonFrameReader
{
    public static async IAsyncEnumerable<byte[]> ReadAsync(
        Stream stream,
        int maxFrameBytes,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFrameBytes, 1024);

        var readBuffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        var frame = new ArrayBufferWriter<byte>(4096);
        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(readBuffer.AsMemory(0, readBuffer.Length), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    // EOF: hand out a final unterminated frame if the peer did not end with \n.
                    if (frame.WrittenCount > 0)
                    {
                        if (frame.WrittenCount > maxFrameBytes) throw new TransportFrameTooLargeException(maxFrameBytes);
                        yield return frame.WrittenSpan.ToArray();
                    }

                    yield break;
                }

                int start = 0;
                for (int i = 0; i < read; i++)
                {
                    if (readBuffer[i] != (byte)'\n') continue;

                    Append(frame, readBuffer.AsSpan(start, i - start), maxFrameBytes);
                    start = i + 1;

                    int length = frame.WrittenCount;
                    if (length > 0 && frame.WrittenSpan[length - 1] == (byte)'\r') length--;
                    if (length > 0)
                    {
                        var line = frame.WrittenSpan[..length].ToArray();
                        frame.ResetWrittenCount();
                        yield return line;
                    }
                    else
                    {
                        frame.ResetWrittenCount();
                    }
                }

                if (start < read)
                {
                    Append(frame, readBuffer.AsSpan(start, read - start), maxFrameBytes);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }
    }

    private static void Append(ArrayBufferWriter<byte> frame, ReadOnlySpan<byte> chunk, int maxFrameBytes)
    {
        if (chunk.IsEmpty) return;
        if (frame.WrittenCount + chunk.Length > maxFrameBytes)
        {
            throw new TransportFrameTooLargeException(maxFrameBytes);
        }

        frame.Write(chunk);
    }
}
