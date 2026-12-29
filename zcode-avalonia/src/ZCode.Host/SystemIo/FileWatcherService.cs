using System.Collections.Concurrent;
using ZCode.Domain.Rpc;
using ZCode.Host.Host;

namespace ZCode.Host.SystemIo;

/// <summary>
/// Dependency-free, cross-platform polling snapshot file watcher matching
/// <c>zcode-core/src/filewatch.rs</c> (500 ms poll, 120 ms settle debounce,
/// 20,000 entries cap, max depth 8, synchronous initial snapshot).
/// </summary>
public sealed class FileWatcherService : IAsyncDisposable
{
    private const int MaxEntries = 20_000;
    private const int MaxDepth = 8;

    private readonly IHostEventSink _events;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _debounceDelay;
    private readonly ConcurrentDictionary<string, WatchEntry> _watchers = new(StringComparer.Ordinal);
    private int _seq = -1;
    private int _disposed;

    public FileWatcherService(
        IHostEventSink events,
        TimeSpan? pollInterval = null,
        TimeSpan? debounceDelay = null)
    {
        _events = events;
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(500);
        _debounceDelay = debounceDelay ?? TimeSpan.FromMilliseconds(120);
    }

    public string Watch(string directoryPath, bool recursive)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var realDir = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(directoryPath)).TrimEnd('/');
        if (!Directory.Exists(realDir))
            throw HostRpcException.InvalidParams($"fs.not-a-directory: {realDir}");

        int idNum = Interlocked.Increment(ref _seq);
        var watchId = $"fw-{idNum}";

        // Synchronous initial snapshot so immediate writes after fs.watch returns are observed.
        var initial = TakeSnapshot(realDir, recursive);
        var cts = new CancellationTokenSource();
        var task = Task.Run(() => PollLoopAsync(watchId, realDir, recursive, initial, cts.Token));
        _watchers[watchId] = new WatchEntry(watchId, realDir, cts, task);
        return watchId;
    }

    public bool Unwatch(string watchId)
    {
        if (!_watchers.TryRemove(watchId, out var entry))
            return false;

        try { entry.Cts.Cancel(); } catch { }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var entries = _watchers.Values.ToArray();
        _watchers.Clear();
        foreach (var entry in entries)
        {
            try { entry.Cts.Cancel(); } catch { }
        }

        foreach (var entry in entries)
        {
            try { await entry.LoopTask.ConfigureAwait(false); } catch { }
            entry.Cts.Dispose();
        }
    }

    private async Task PollLoopAsync(
        string watchId,
        string dirPath,
        bool recursive,
        Dictionary<string, (long MtimeMs, long Size)> before,
        CancellationToken ct)
    {
        try
        {
            // PeriodicTimer paces the first tick one interval after start (same as the old
            // Task.Delay-first loop) and cancels through WaitForNextTickAsync(ct) cleanly.
            using var timer = new PeriodicTimer(_pollInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                var after = TakeSnapshot(dirPath, recursive);
                if (SnapshotsEqual(before, after))
                    continue;

                await Task.Delay(_debounceDelay, ct).ConfigureAwait(false);
                var settled = TakeSnapshot(dirPath, recursive);
                if (SnapshotsEqual(before, settled))
                    continue;

                var changedPath = DetectSingleChangedPath(before, settled);
                before = settled;

                _events.Emit(DomainProtocol.Events.FsChanged, writer =>
                {
                    writer.WriteString("watchId", watchId);
                    writer.WriteString("dirPath", dirPath);
                    if (changedPath is not null)
                        writer.WriteString("changedPath", changedPath);
                    writer.WritePropertyName("paths");
                    writer.WriteStartArray();
                    if (changedPath is not null)
                        writer.WriteStringValue(changedPath);
                    writer.WriteEndArray();
                });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static Dictionary<string, (long MtimeMs, long Size)> TakeSnapshot(string rootDir, bool recursive)
    {
        var map = new Dictionary<string, (long MtimeMs, long Size)>(StringComparer.Ordinal);
        Walk(rootDir, recursive, 0, map);
        return map;
    }

    private static void Walk(
        string dir,
        bool recursive,
        int depth,
        Dictionary<string, (long MtimeMs, long Size)> map)
    {
        if (depth >= MaxDepth || map.Count >= MaxEntries)
            return;

        IEnumerable<string> children;
        try
        {
            children = Directory.EnumerateFileSystemEntries(dir);
        }
        catch
        {
            return;
        }

        foreach (var child in children)
        {
            if (map.Count >= MaxEntries)
                return;

            var norm = GitEngine.NormalizePath(child);
            try
            {
                var attrs = File.GetAttributes(child);
                bool isSymlink = (attrs & FileAttributes.ReparsePoint) != 0;
                if (isSymlink)
                {
                    map[norm] = (0, 0);
                    continue;
                }

                if ((attrs & FileAttributes.Directory) != 0)
                {
                    var di = new DirectoryInfo(child);
                    long mtime = ToUnixMs(di.LastWriteTimeUtc);
                    map[norm] = (mtime, 0);
                    if (recursive && depth + 1 < MaxDepth)
                        Walk(child, recursive: true, depth + 1, map);
                }
                else
                {
                    var fi = new FileInfo(child);
                    long mtime = ToUnixMs(fi.LastWriteTimeUtc);
                    map[norm] = (mtime, fi.Length);
                }
            }
            catch
            {
            }
        }
    }

    private static bool SnapshotsEqual(
        Dictionary<string, (long MtimeMs, long Size)> a,
        Dictionary<string, (long MtimeMs, long Size)> b)
    {
        if (a.Count != b.Count)
            return false;
        foreach (var kv in a)
        {
            if (!b.TryGetValue(kv.Key, out var other) || other != kv.Value)
                return false;
        }
        return true;
    }

    private static string? DetectSingleChangedPath(
        Dictionary<string, (long MtimeMs, long Size)> before,
        Dictionary<string, (long MtimeMs, long Size)> after)
    {
        string? addedPath = null;
        (long MtimeMs, long Size) addedStamp = default;
        int addedCount = 0;

        foreach (var kv in after)
        {
            if (!before.TryGetValue(kv.Key, out var prev) || prev != kv.Value)
            {
                addedCount++;
                addedPath = kv.Key;
                addedStamp = kv.Value;
                if (addedCount > 1)
                    return null;
            }
        }

        string? removedPath = null;
        (long MtimeMs, long Size) removedStamp = default;
        int removedCount = 0;

        foreach (var kv in before)
        {
            if (!after.ContainsKey(kv.Key))
            {
                removedCount++;
                removedPath = kv.Key;
                removedStamp = kv.Value;
                if (removedCount > 1)
                    return null;
            }
        }

        if (addedCount == 1 && removedCount == 0)
            return addedPath;
        if (addedCount == 0 && removedCount == 1)
            return removedPath;
        if (addedCount == 1 && removedCount == 1 && addedStamp == removedStamp)
            return addedPath;

        return null;
    }

    private static long ToUnixMs(DateTime utc)
    {
        try
        {
            return new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        }
        catch
        {
            return 0;
        }
    }

    private sealed record WatchEntry(string WatchId, string DirPath, CancellationTokenSource Cts, Task LoopTask);
}
