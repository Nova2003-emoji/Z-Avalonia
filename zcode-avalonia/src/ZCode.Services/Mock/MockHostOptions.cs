using ZCode.Domain.Rpc;

namespace ZCode.Services.Mock;

/// <summary>Knobs for the offline Mock host. Tests set <see cref="Realtime"/> = false.</summary>
public sealed record MockHostOptions
{
    /// <summary>Rows seeded into the first created session (exercises rowsRange paging).</summary>
    public int SeedMessages { get; init; } = 1000;

    /// <summary>Delay between streamed chunks when <see cref="Realtime"/> is true.</summary>
    public int LatencyMs { get; init; } = 24;

    /// <summary>Number of <c>part.delta</c> frames per reply.</summary>
    public int StreamChunks { get; init; } = 40;

    /// <summary>Emit one <c>evt.interaction.requested</c> after the first streamed reply.</summary>
    public bool PromptPermissionOnFirstSend { get; init; } = true;

    /// <summary>false = emit everything as fast as possible (unit tests / replay determinism).</summary>
    public bool Realtime { get; init; } = true;

    /// <summary>
    /// Rich offline demo data (<c>ZCODE_MOCK_RICH=1</c>): multi-project sidebar, multi-turn
    /// transcript with thinking/tool calls/code/diff, file tree, git changes, plans, background
    /// tasks, context composition and usage stats. Defaults off so existing mock tests are intact.
    /// </summary>
    public bool Rich { get; init; }

    public string HostdVersion { get; init; } = $"{DomainProtocol.ProductVersion}-mock";

    /// <summary>
    /// Environment overrides used by the shell and by perf runs:
    /// <c>ZCODE_MOCK_SEED</c>, <c>ZCODE_MOCK_LATENCY_MS</c>, <c>ZCODE_MOCK_CHUNKS</c>,
    /// <c>ZCODE_MOCK_PERMISSION</c> (0/1).
    /// </summary>
    public static MockHostOptions FromEnvironment()
    {
        static int ReadInt(string name, int fallback)
        {
            var raw = Environment.GetEnvironmentVariable(name);
            return int.TryParse(raw, out var value) ? value : fallback;
        }

        var defaults = new MockHostOptions();
        var permission = Environment.GetEnvironmentVariable("ZCODE_MOCK_PERMISSION");
        var realtime = Environment.GetEnvironmentVariable("ZCODE_MOCK_REALTIME");
        var rich = Environment.GetEnvironmentVariable("ZCODE_MOCK_RICH");
        return new MockHostOptions
        {
            SeedMessages = Math.Max(0, ReadInt("ZCODE_MOCK_SEED", defaults.SeedMessages)),
            LatencyMs = Math.Clamp(ReadInt("ZCODE_MOCK_LATENCY_MS", defaults.LatencyMs), 0, 2000),
            StreamChunks = Math.Clamp(ReadInt("ZCODE_MOCK_CHUNKS", defaults.StreamChunks), 1, 400),
            PromptPermissionOnFirstSend = permission is null
                ? defaults.PromptPermissionOnFirstSend
                : permission is "1" or "true",
            Realtime = realtime is null
                ? defaults.Realtime
                : !(string.Equals(realtime, "0", StringComparison.Ordinal) ||
                    string.Equals(realtime, "false", StringComparison.OrdinalIgnoreCase)),
            Rich = string.Equals(rich, "1", StringComparison.Ordinal) ||
                   string.Equals(rich, "true", StringComparison.OrdinalIgnoreCase),
        };
    }
}
