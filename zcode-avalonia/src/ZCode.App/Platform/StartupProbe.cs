using System.Diagnostics;

namespace ZCode.App.Platform;

/// <summary>
/// Minimal startup/perf probe. Writes only to stderr (stdout is reserved for RPC in child
/// processes; the UI keeps the same convention so piped logs never pollute frames).
/// <para>
/// Debug scaffolding: <see cref="Log"/> is <see cref="ConditionalAttribute"/> on
/// <c>ZCODE_DEV_HARNESS</c>, so every callsite compiles away to nothing (no argument evaluation,
/// no stopwatch, no strings) in production builds.
/// </para>
/// </summary>
public static class StartupProbe
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();

    /// <summary>Milliseconds since process start (read by the perf bench harness).</summary>
    public static long ElapsedMs => Watch.ElapsedMilliseconds;

    [Conditional("ZCODE_DEV_HARNESS")]
    public static void Log(string stage, string? detail = null)
    {
        var suffix = detail is null ? string.Empty : " " + detail;
        Console.Error.WriteLine($"[perf] {stage} ms={Watch.ElapsedMilliseconds}{suffix}");
    }
}
