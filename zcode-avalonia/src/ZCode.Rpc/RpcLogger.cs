namespace ZCode.Rpc;

public enum RpcLogLevel
{
    Trace,
    Debug,
    Info,
    Warning,
    Error,
}

/// <summary>
/// Minimal logger abstraction. stdout is reserved for RPC frames, so the default sink writes
/// to stderr (same convention as TKCode and the official agent).
/// </summary>
public interface IRpcLogger
{
    void Log(RpcLogLevel level, string message, Exception? error = null);
}

public sealed class NullRpcLogger : IRpcLogger
{
    public static readonly NullRpcLogger Instance = new();

    public void Log(RpcLogLevel level, string message, Exception? error = null)
    {
    }
}

/// <summary>Timestamped stderr logger. <c>ZCODE_RPC_TRACE=1</c> raises the level to trace.</summary>
public sealed class StderrRpcLogger : IRpcLogger
{
    private readonly bool _trace;

    public StderrRpcLogger(bool trace = false)
    {
        _trace = trace || Environment.GetEnvironmentVariable("ZCODE_RPC_TRACE") == "1";
    }

    public void Log(RpcLogLevel level, string message, Exception? error = null)
    {
        if (!_trace && level is RpcLogLevel.Trace or RpcLogLevel.Debug) return;

        var line = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] [{level.ToString().ToLowerInvariant()}] {message}";
        Console.Error.WriteLine(line);
        if (error is not null)
        {
            Console.Error.WriteLine(error.ToString());
        }
    }
}
