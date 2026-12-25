using System.Diagnostics;

namespace ZCode.App.Platform;

/// <summary>
/// Minimal startup/perf probe. Writes only to stderr (stdout is reserved for RPC in child
/// processes; the UI keeps the same convention so piped logs never pollute frames).
/// </summary>
public static class StartupProbe
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();

    public static long ElapsedMs => Watch.ElapsedMilliseconds;

    public static void Log(string stage, string? detail = null)
    {
        var suffix = detail is null ? string.Empty : " " + detail;
        Console.Error.WriteLine($"[perf] {stage} ms={Watch.ElapsedMilliseconds}{suffix}");
    }
}
