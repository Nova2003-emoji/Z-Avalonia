using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// Guards the wire contract fixtures: every frame a replay file contains must deserialize into the
/// DTO that models it, so a shape drift fails here instead of at runtime in the UI.
/// </summary>
public sealed class WireContractTests
{
    private static IEnumerable<JsonDocument> Frames(string fixture)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture);
        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            yield return JsonDocument.Parse(line);
        }
    }

    [Fact]
    public void Session_frames_deserialize_with_their_payload()
    {
        int frames = 0;
        foreach (var document in Frames("session-stream.ndjson"))
        {
            using (document)
            {
                var root = document.RootElement;
                if (!root.TryGetProperty("method", out var method) ||
                    method.GetString() != DomainProtocol.Events.SessionFrame)
                {
                    continue;
                }

                var frame = JsonSerializer.Deserialize(root.GetProperty("params"), ZCodeJson.Info<SessionFrameParams>());
                Assert.NotNull(frame);
                Assert.False(string.IsNullOrEmpty(frame!.Topic));
                Assert.True(
                    string.Equals(frame.Payload.Kind, "snapshot", StringComparison.Ordinal) ||
                    string.Equals(frame.Payload.Kind, "deltas", StringComparison.Ordinal),
                    $"unexpected payload kind {frame.Payload.Kind}");
                frames++;
            }
        }

        Assert.True(frames >= 3, $"expected several session frames, saw {frames}");
    }

    [Fact]
    public void Interaction_frames_deserialize()
    {
        var requested = Frames("session-stream.ndjson")
            .Select(document =>
            {
                using (document)
                {
                    var root = document.RootElement;
                    if (root.GetProperty("method").GetString() != DomainProtocol.Events.InteractionRequested)
                    {
                        return null;
                    }

                    return JsonSerializer.Deserialize(root.GetProperty("params"),
                        ZCodeJson.Info<InteractionRequestedParams>());
                }
            })
            .FirstOrDefault(value => value is not null);

        Assert.NotNull(requested);
        Assert.Equal("perm_77", requested!.InteractionId);

        // Options are nested in the agent payload; the domain mapping must lift them.
        var mapped = ZCode.Services.DtoMapping.ToRequest(requested);
        Assert.Equal("perm_77", mapped.Id);
        Assert.Equal(2, mapped.Options.Count);
        Assert.Equal("允许一次", mapped.Options[0].Label);
    }

    [Fact]
    public void RowsRange_response_deserializes()
    {
        var result = Frames("session-messages.ndjson")
            .Select(document =>
            {
                using (document)
                {
                    return JsonSerializer.Deserialize(document.RootElement.GetProperty("result"),
                        ZCodeJson.Info<SessionRowsRangeResult>());
                }
            })
            .First();

        Assert.NotNull(result);
        Assert.Equal(800, result!.RowsRange.Start);
        Assert.Equal(2, result.Items.Length);
        Assert.Equal(1798024000000, result.Items[0].CreatedAt);
    }
}
