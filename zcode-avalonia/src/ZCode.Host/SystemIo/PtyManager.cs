using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ZCode.Domain.Rpc;
using ZCode.Host.Agent;
using ZCode.Host.Host;

namespace ZCode.Host.SystemIo;

public sealed record PtyOpenInfo(string PtyId, string Shell, int Cols, int Rows, string Cwd);

/// <summary>
/// Cross-platform native PTY manager matching <c>zcode-core/src/terminal.rs</c>.
/// Uses Windows ConPTY (<c>CreatePseudoConsole</c>) on Windows and POSIX PTY
/// (<c>posix_openpt</c> + <c>fork</c>/<c>execve</c> + <c>ioctl(TIOCSWINSZ)</c>) on Linux/macOS.
/// Zero external NuGet packages and 100% NativeAOT compatible.
/// </summary>
public sealed partial class PtyManager : IAsyncDisposable
{
    private const int MinDim = 1;
    private const int MaxDim = 500;
    private const int DefaultCols = 120;
    private const int DefaultRows = 32;

    /// <summary>PTY read chunk size; buffers are pooled (<see cref="ArrayPool{T}"/>) per read loop.</summary>
    private const int ReadBufferSize = 8192;

    private readonly IHostEventSink _events;
    private readonly ConcurrentDictionary<string, IPtySession> _sessions = new(StringComparer.Ordinal);
    private long _nextId = -1;
    private int _disposed;

    public PtyManager(IHostEventSink events)
    {
        _events = events;
    }

    public PtyOpenInfo Open(string? cwd, int? cols, int? rows)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var resolvedCwd = ResolveCwd(cwd);
        var shell = ResolveShell();
        int c = Math.Clamp(cols ?? DefaultCols, MinDim, MaxDim);
        int r = Math.Clamp(rows ?? DefaultRows, MinDim, MaxDim);
        var ptyId = Interlocked.Increment(ref _nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);

        try
        {
            IPtySession session = OperatingSystem.IsWindows()
                ? WindowsConPtySession.Start(ptyId, shell, resolvedCwd, (short)c, (short)r, OnData, OnExit)
                : UnixPtySession.Start(ptyId, shell, resolvedCwd, (ushort)c, (ushort)r, OnData, OnExit);

            _sessions[ptyId] = session;
            return new PtyOpenInfo(ptyId, shell, c, r, GitEngine.NormalizePath(resolvedCwd));
        }
        catch (HostRpcException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never leak host stack traces to the client surface: the type + message is enough to
            // diagnose a failed terminal open, and the full trace stays in the host log.
            throw PtyFailed(ex.Message);
        }
    }

    public int Write(string ptyId, string data)
    {
        if (!_sessions.TryGetValue(ptyId, out var session))
            throw PtyNotFound(ptyId);

        var bytes = Encoding.UTF8.GetBytes(data);
        if (bytes.Length > 0)
            session.Write(bytes);
        return bytes.Length;
    }

    public (int Cols, int Rows) Resize(string ptyId, int? cols, int? rows)
    {
        if (!_sessions.TryGetValue(ptyId, out var session))
            throw PtyNotFound(ptyId);

        int c = Math.Clamp(cols ?? DefaultCols, MinDim, MaxDim);
        int r = Math.Clamp(rows ?? DefaultRows, MinDim, MaxDim);
        session.Resize((ushort)c, (ushort)r);
        return (c, r);
    }

    public bool Close(string ptyId)
    {
        if (!_sessions.TryRemove(ptyId, out var session))
            return false;

        session.Dispose();
        return true;
    }

    public bool HasTerminalUnderPath(string path)
    {
        var normTarget = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(path)).TrimEnd('/');
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var s in _sessions.Values)
        {
            var normCwd = GitEngine.NormalizePath(GitEngine.RealPathOrSelf(s.Cwd)).TrimEnd('/');
            if (string.Equals(normCwd, normTarget, cmp)
                || normCwd.StartsWith(normTarget + "/", cmp))
            {
                return true;
            }
        }
        return false;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        var snapshot = _sessions.Values.ToArray();
        _sessions.Clear();
        foreach (var s in snapshot)
        {
            try { s.Dispose(); } catch { }
        }
        return ValueTask.CompletedTask;
    }

    private void OnData(string ptyId, long chunkSeq, string text)
    {
        if (string.IsNullOrEmpty(text))
            return;

        _events.EmitPtyData(ptyId, chunkSeq, text);
    }

    private void OnExit(string ptyId, int? exitCode)
    {
        _sessions.TryRemove(ptyId, out _);
        _events.EmitPtyExit(ptyId, exitCode);
    }

    private static string ResolveCwd(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested) && Directory.Exists(requested))
            return Path.GetFullPath(requested);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
            return home;

        return Directory.GetCurrentDirectory();
    }

    public static string ResolveShell()
    {
        if (OperatingSystem.IsWindows())
        {
            var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var name in new[] { "pwsh.exe", "powershell.exe" })
            {
                foreach (var dir in pathDirs)
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate))
                        return candidate;
                }
            }

            var comspec = Environment.GetEnvironmentVariable("COMSPEC");
            if (!string.IsNullOrWhiteSpace(comspec) && File.Exists(comspec))
                return comspec;

            return "cmd.exe";
        }

        string?[] candidates =
        [
            Environment.GetEnvironmentVariable("SHELL"),
            "/bin/zsh",
            "/bin/bash",
            "/bin/sh",
        ];

        foreach (var cand in candidates)
        {
            if (!string.IsNullOrWhiteSpace(cand) && File.Exists(cand))
                return cand;
        }

        throw PtyFailed("no usable shell found for terminal");
    }

    private static Dictionary<string, string> BuildEnvironment()
    {
        var env = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry de in Environment.GetEnvironmentVariables())
        {
            if (de.Key is string k && de.Value is string v)
                env[k] = v;
        }
        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        env["TERM_PROGRAM"] = "zcode";
        return env;
    }

    private static HostRpcException PtyNotFound(string ptyId) =>
        new(HostErrorCodes.PtyError, $"pty not found: {ptyId}", DomainErrorCodes.PtyNotFound, retryable: false);

    private static HostRpcException PtyFailed(string message) =>
        new(HostErrorCodes.PtyError, message, DomainErrorCodes.PtyFailed, retryable: false);

    /// <summary>
    /// Decodes complete UTF-8 prefix from <paramref name="buffer"/>, keeping any incomplete
    /// trailing multi-byte sequence for the next read.
    /// </summary>
    internal static string DecodeUtf8Streaming(ref List<byte> pending, ReadOnlySpan<byte> incoming, bool flush)
    {
        if (pending.Count == 0)
        {
            // Fast path: nothing carried over, so decode straight from the read buffer (zero copy).
            // Only a trailing partial sequence (0-3 bytes) is retained for the next read.
            if (incoming.IsEmpty)
                return "";

            if (flush)
                return Encoding.UTF8.GetString(incoming);

            int validLen = FindIncompleteSequenceStart(incoming, incoming.Length);
            if (validLen == incoming.Length)
                return Encoding.UTF8.GetString(incoming);

            var decoded = Encoding.UTF8.GetString(incoming[..validLen]);
            // Keep the whole partial sequence (lead + any continuation bytes already read) so the
            // pending path sees exactly the same byte run as before.
            for (int i = validLen; i < incoming.Length; i++)
                pending.Add(incoming[i]);
            return decoded;
        }

        if (!incoming.IsEmpty)
            pending.AddRange(incoming);

        if (flush)
        {
            var all = Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(pending));
            pending.Clear();
            return all;
        }

        int keepFrom = FindIncompleteSequenceStart(CollectionsMarshal.AsSpan(pending), pending.Count);
        if (keepFrom == 0)
            return "";

        var span = CollectionsMarshal.AsSpan(pending)[..keepFrom];
        var text = Encoding.UTF8.GetString(span);
        if (keepFrom == pending.Count)
            pending.Clear();
        else
            pending.RemoveRange(0, keepFrom);
        return text;
    }

    /// <summary>
    /// Returns the length of the decodable prefix of <paramref name="buffer"/>: an incomplete
    /// multi-byte sequence split across reads is left in the tail (checked within the last 3 bytes).
    /// </summary>
    private static int FindIncompleteSequenceStart(ReadOnlySpan<byte> buffer, int count)
    {
        // The old scan inspected only the last 3 bytes: find the lead byte of the sequence that
        // ends in the buffer (walking back over continuation bytes) and count how many of its bytes
        // are already present. 0xC0-0xFF opens a 2/3/4-byte sequence; a lone 0x80-0xBF/0xF8+ is
        // treated as a 1-byte unit (never split), exactly like the original implementation.
        int lead = count - 1;
        int back = Math.Max(0, count - 4);
        while (lead >= back && (buffer[lead] & 0xC0) == 0x80)
            lead--;

        if (lead < back)
            return count; // > 4 trailing non-ASCII bytes: nothing to keep (matches old scan).

        byte b = buffer[lead];
        if ((b & 0x80) == 0)
            return count; // ASCII

        if ((b & 0xC0) != 0xC0)
            return count; // stray continuation / invalid lead: treated as a complete unit

        int expected = (b & 0xE0) == 0xC0 ? 2
            : (b & 0xF0) == 0xE0 ? 3
            : (b & 0xF8) == 0xF0 ? 4
            : 1;
        int available = count - lead;
        return available < expected ? lead : count;
    }

    private interface IPtySession : IDisposable
    {
        string Cwd { get; }
        void Write(byte[] bytes);
        void Resize(ushort cols, ushort rows);
    }

    // =========================================================================
    // Unix POSIX PTY implementation (Linux & macOS)
    // =========================================================================
    private sealed partial class UnixPtySession : IPtySession
    {
        private const int O_RDWR = 2;
        private const int O_NOCTTY = 0x100; // Linux; macOS is 0x20000
        private const int WNOHANG = 1;
        private const int SIGHUP = 1;
        private const int SIGTERM = 15;
        private const int SIGKILL = 9;

        /// <summary>Grace period between <c>SIGTERM</c> to the process group and the follow-up <c>SIGKILL</c>.</summary>
        private static readonly TimeSpan TermGrace = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan ReapTimeout = TimeSpan.FromSeconds(2);

        private readonly string _ptyId;
        private readonly int _masterFd;
        private readonly int _childPid;
        private readonly SafeFileHandle _masterHandle;
        private readonly FileStream _stream;
        private readonly Lock _writeGate = new();
        private readonly Action<string, long, string> _onData;
        private readonly Action<string, int?> _onExit;

        /// <summary>Completed by <see cref="WaitLoop"/> once the shell has been reaped (no Dispose race).</summary>
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _closed;
        private int _treeKilled;
        private long _chunkSeq;

        public string Cwd { get; }

        private UnixPtySession(
            string ptyId,
            string cwd,
            int masterFd,
            int childPid,
            Action<string, long, string> onData,
            Action<string, int?> onExit)
        {
            _ptyId = ptyId;
            Cwd = cwd;
            _masterFd = masterFd;
            _childPid = childPid;
            _onData = onData;
            _onExit = onExit;
            _masterHandle = new SafeFileHandle((nint)masterFd, ownsHandle: true);
            _stream = new FileStream(_masterHandle, FileAccess.ReadWrite, bufferSize: 8192, isAsync: false);

            var readThread = new Thread(ReadLoop) { IsBackground = true, Name = $"pty-read-{ptyId}" };
            readThread.Start();

            var waitThread = new Thread(WaitLoop) { IsBackground = true, Name = $"pty-wait-{ptyId}" };
            waitThread.Start();
        }

        public static UnixPtySession Start(
            string ptyId,
            string shell,
            string cwd,
            ushort cols,
            ushort rows,
            Action<string, long, string> onData,
            Action<string, int?> onExit)
        {
            int noCtty = OperatingSystem.IsMacOS() ? 0x20000 : O_NOCTTY;
            int masterFd = posix_openpt(O_RDWR | noCtty);
            if (masterFd < 0)
                throw PtyFailed($"posix_openpt failed (errno={Marshal.GetLastPInvokeError()})");

            if (grantpt(masterFd) != 0 || unlockpt(masterFd) != 0)
            {
                close(masterFd);
                throw PtyFailed($"grantpt/unlockpt failed (errno={Marshal.GetLastPInvokeError()})");
            }

            nint slaveNamePtr = ptsname(masterFd);
            if (slaveNamePtr == 0)
            {
                close(masterFd);
                throw PtyFailed("ptsname returned null");
            }

            var slaveName = Marshal.PtrToStringUTF8(slaveNamePtr);
            if (string.IsNullOrEmpty(slaveName))
            {
                close(masterFd);
                throw PtyFailed("ptsname returned empty string");
            }

            SetWinSize(masterFd, cols, rows);

            // Use posix_spawn so no managed .NET code ever runs after fork().
            // Opening slaveName without O_NOCTTY after POSIX_SPAWN_SETSID automatically
            // makes the slave PTY the child's controlling terminal.
            var env = BuildEnvironment();
            var allocated = new List<nint>();
            nint fileActions = Marshal.AllocHGlobal(256);
            nint spawnAttr = Marshal.AllocHGlobal(512);
            bool actionsInit = false;
            bool attrInit = false;

            try
            {
                if (posix_spawn_file_actions_init(fileActions) != 0)
                    throw PtyFailed("posix_spawn_file_actions_init failed");
                actionsInit = true;

                if (posix_spawnattr_init(spawnAttr) != 0)
                    throw PtyFailed("posix_spawnattr_init failed");
                attrInit = true;

                short setsidFlag = OperatingSystem.IsMacOS() ? (short)0x0400 : (short)0x0080;
                posix_spawnattr_setflags(spawnAttr, setsidFlag);

                posix_spawn_file_actions_addclose(fileActions, masterFd);
                posix_spawn_file_actions_addchdir_np(fileActions, cwd);
                posix_spawn_file_actions_addopen(fileActions, 0, slaveName, O_RDWR, 0);
                posix_spawn_file_actions_adddup2(fileActions, 0, 1);
                posix_spawn_file_actions_adddup2(fileActions, 0, 2);

                nint shellPtr = AllocUtf8(shell, allocated);
                var argvPtrs = new nint[] { shellPtr, 0 };
                nint argvBlock = AllocPtrArray(argvPtrs, allocated);

                var envPtrs = new nint[env.Count + 1];
                int idx = 0;
                foreach (var kv in env)
                    envPtrs[idx++] = AllocUtf8($"{kv.Key}={kv.Value}", allocated);
                envPtrs[idx] = 0;
                nint envpBlock = AllocPtrArray(envPtrs, allocated);

                int rc = posix_spawn(out int pid, shellPtr, fileActions, spawnAttr, argvBlock, envpBlock);
                if (rc != 0)
                    throw PtyFailed($"posix_spawn failed (rc={rc})");

                return new UnixPtySession(ptyId, cwd, masterFd, pid, onData, onExit);
            }
            catch
            {
                if (masterFd >= 0)
                {
                    try { close(masterFd); } catch { }
                }
                throw;
            }
            finally
            {
                if (actionsInit) posix_spawn_file_actions_destroy(fileActions);
                if (attrInit) posix_spawnattr_destroy(spawnAttr);
                Marshal.FreeHGlobal(fileActions);
                Marshal.FreeHGlobal(spawnAttr);
                FreeAll(allocated);
            }
        }

        public void Write(byte[] bytes)
        {
            if (Volatile.Read(ref _closed) != 0)
                return;
            lock (_writeGate)
            {
                if (Volatile.Read(ref _closed) != 0)
                    return;
                _stream.Write(bytes, 0, bytes.Length);
                _stream.Flush();
            }
        }

        public void Resize(ushort cols, ushort rows)
        {
            if (Volatile.Read(ref _closed) != 0)
                return;
            SetWinSize(_masterFd, cols, rows);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
                return;

            // The child was spawned with POSIX_SPAWN_SETSID, so it leads its own session and process
            // group with pgid == _childPid. Killing the *group* reaps grandchildren (build daemons,
            // watchers, nested shells) that would otherwise be re-parented to init and leak.
            KillProcessTree();

            try { _stream.Dispose(); } catch { }
            try { _masterHandle.Dispose(); } catch { }
        }

        /// <summary>
        /// Terminates the whole process group: <c>SIGHUP</c>/<c>SIGTERM</c> to <c>-pgid</c>, a short grace
        /// period, then <c>SIGKILL</c>. Because the child may have been reaped already (and its pid
        /// recycled by an unrelated process), the group is only signalled while the leader is still
        /// a live member; signals to a dead group simply fail with <c>ESRCH</c> and are ignored.
        /// </summary>
        private void KillProcessTree()
        {
            // Never signal pid <= 1: kill(0, sig) signals the host's own group and kill(-1, sig)
            // signals every process owned by the current user!
            if (_childPid <= 1)
                return;
            if (Interlocked.Exchange(ref _treeKilled, 1) != 0)
                return;

            void Signal(int sig)
            {
                // Process-group form: a negative pid targets every member of pgid == |pid|.
                if (kill(-_childPid, sig) != 0)
                {
                    // Group already gone (no zombies left) or the pid was never a group leader:
                    // fall back to the leader pid itself so at least the direct child dies.
                    try { kill(_childPid, sig); } catch { }
                }
            }

            Signal(SIGHUP);
            Signal(SIGTERM);

            if (!_exited.Task.Wait(TermGrace))
            {
                Signal(SIGKILL);
                _exited.Task.Wait(ReapTimeout);
            }
            else
            {
                // Leader reaped, but grandchildren in the same group may still be alive.
                Signal(SIGKILL);
            }
        }

        private void ReadLoop()
        {
            var buf = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
            var pending = new List<byte>(256);
            try
            {
                while (Volatile.Read(ref _closed) == 0)
                {
                    int n = _stream.Read(buf, 0, ReadBufferSize);
                    if (n <= 0)
                        break;
                    var text = DecodeUtf8Streaming(ref pending, buf.AsSpan(0, n), flush: false);
                    if (!string.IsNullOrEmpty(text))
                    {
                        var seq = Interlocked.Increment(ref _chunkSeq);
                        _onData(_ptyId, seq, text);
                    }
                }
            }
            catch
            {
                // Master fd closed or EIO on slave EOF
            }
            finally
            {
                var tail = DecodeUtf8Streaming(ref pending, ReadOnlySpan<byte>.Empty, flush: true);
                if (!string.IsNullOrEmpty(tail))
                {
                    var seq = Interlocked.Increment(ref _chunkSeq);
                    _onData(_ptyId, seq, tail);
                }
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private void WaitLoop()
        {
            int? exitCode = null;
            try
            {
                while (true)
                {
                    int r = waitpid(_childPid, out int status, WNOHANG);
                    if (r == _childPid)
                    {
                        if ((status & 0x7F) == 0)
                            exitCode = (status >> 8) & 0xFF;
                        else
                            exitCode = 128 + (status & 0x7F);
                        break;
                    }
                    if (r < 0)
                        break;
                    if (Volatile.Read(ref _closed) != 0)
                    {
                        // Reap child after SIGKILL
                        waitpid(_childPid, out _, 0);
                        break;
                    }
                    Thread.Sleep(100);
                }
            }
            catch
            {
            }
            finally
            {
                _exited.TrySetResult();
                bool wasAlreadyClosed = Interlocked.Exchange(ref _closed, 1) != 0;
                try { _stream.Dispose(); } catch { }
                try { _masterHandle.Dispose(); } catch { }
                if (!wasAlreadyClosed)
                    _onExit(_ptyId, exitCode);
            }
        }

        private static void SetWinSize(int fd, ushort cols, ushort rows)
        {
            var ws = new WinSize { ws_row = rows, ws_col = cols, ws_xpixel = 0, ws_ypixel = 0 };
            ulong req = OperatingSystem.IsMacOS() ? 0x80087467UL : 0x5414UL;
            ioctl_winsize(fd, req, in ws);
        }

        private static nint AllocUtf8(string s, List<nint> tracker)
        {
            var p = Marshal.StringToCoTaskMemUTF8(s);
            tracker.Add(p);
            return p;
        }

        private static nint AllocPtrArray(nint[] ptrs, List<nint> tracker)
        {
            var block = Marshal.AllocCoTaskMem(ptrs.Length * nint.Size);
            for (int i = 0; i < ptrs.Length; i++)
                Marshal.WriteIntPtr(block, i * nint.Size, ptrs[i]);
            tracker.Add(block);
            return block;
        }

        private static void FreeAll(List<nint> tracker)
        {
            foreach (var p in tracker)
                Marshal.FreeCoTaskMem(p);
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct WinSize
        {
            public ushort ws_row;
            public ushort ws_col;
            public ushort ws_xpixel;
            public ushort ws_ypixel;
        }

        // ---- POSIX libc bindings (source-generated, NativeAOT-safe) ----
        // Paths are passed as UTF-8 C strings (POSIX ABI). File actions / spawn attributes are
        // opaque pointers to caller-owned native storage, so they stay plain nint handles.

        [LibraryImport("libc", SetLastError = true)]
        private static partial int posix_openpt(int flags);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int grantpt(int fd);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int unlockpt(int fd);

        [LibraryImport("libc", SetLastError = true)]
        private static partial nint ptsname(int fd);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int close(int fd);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
        private static partial int posix_spawn_file_actions_init(nint file_actions);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
        private static partial int posix_spawn_file_actions_destroy(nint file_actions);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addclose")]
        private static partial int posix_spawn_file_actions_addclose(nint file_actions, int fd);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
        private static partial int posix_spawn_file_actions_adddup2(nint file_actions, int fd, int newfd);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addopen", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int posix_spawn_file_actions_addopen(nint file_actions, int fd, string path, int oflag, int mode);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np", StringMarshalling = StringMarshalling.Utf8)]
        private static partial int posix_spawn_file_actions_addchdir_np(nint file_actions, string path);

        [LibraryImport("libc", EntryPoint = "posix_spawnattr_init")]
        private static partial int posix_spawnattr_init(nint attr);

        [LibraryImport("libc", EntryPoint = "posix_spawnattr_destroy")]
        private static partial int posix_spawnattr_destroy(nint attr);

        [LibraryImport("libc", EntryPoint = "posix_spawnattr_setflags")]
        private static partial int posix_spawnattr_setflags(nint attr, short flags);

        [LibraryImport("libc", EntryPoint = "posix_spawn")]
        private static partial int posix_spawn(
            out int pid,
            nint path,
            nint file_actions,
            nint attrp,
            nint argv,
            nint envp);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int waitpid(int pid, out int status, int options);

        [LibraryImport("libc", SetLastError = true)]
        private static partial int kill(int pid, int sig);

        [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static partial int ioctl_winsize(int fd, ulong request, in WinSize ws);
    }

    // =========================================================================
    // Windows ConPTY implementation (CreatePseudoConsole)
    // =========================================================================
    internal sealed partial class WindowsConPtySession : IPtySession
    {
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const int STARTF_USESTDHANDLES = 0x00000100;
        private const nint PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
        private const uint INFINITE = 0xFFFFFFFF;

        private readonly string _ptyId;
        private nint _hPC;
        private readonly SafeWaitHandle _processHandle;

        /// <summary>
        /// Kill-on-close job object assigned to the shell process. Closing a terminal (or the host
        /// crashing) closes the job handle and takes the whole tree — <c>pwsh</c> → <c>node</c>/<c>dotnet</c>
        /// grandchildren — with it. <c>null</c> everywhere except Windows / when the job cannot be created.
        /// </summary>
        private readonly ProcessTreeGuard? _treeGuard;
        private readonly FileStream _inStream;
        private readonly FileStream _outStream;
        private readonly Lock _writeGate = new();
        private readonly Lock _hpcGate = new();
        private readonly Action<string, long, string> _onData;
        private readonly Action<string, int?> _onExit;
        private int _closed;
        private long _chunkSeq;

        public string Cwd { get; }

        private WindowsConPtySession(
            string ptyId,
            string cwd,
            nint hPC,
            nint hProcess,
            ProcessTreeGuard? treeGuard,
            SafeFileHandle hPipeInWrite,
            SafeFileHandle hPipeOutRead,
            Action<string, long, string> onData,
            Action<string, int?> onExit)
        {
            _ptyId = ptyId;
            Cwd = cwd;
            _hPC = hPC;
            _treeGuard = treeGuard;
            _processHandle = new SafeWaitHandle(hProcess, ownsHandle: true);
            _inStream = new FileStream(hPipeInWrite, FileAccess.Write, bufferSize: 4096, isAsync: false);
            _outStream = new FileStream(hPipeOutRead, FileAccess.Read, bufferSize: 8192, isAsync: false);
            _onData = onData;
            _onExit = onExit;

            var readThread = new Thread(ReadLoop) { IsBackground = true, Name = $"conpty-read-{ptyId}" };
            readThread.Start();

            var waitThread = new Thread(WaitLoop) { IsBackground = true, Name = $"conpty-wait-{ptyId}" };
            waitThread.Start();
        }

        public static WindowsConPtySession Start(
            string ptyId,
            string shell,
            string cwd,
            short cols,
            short rows,
            Action<string, long, string> onData,
            Action<string, int?> onExit)
        {
            if (!CreatePipe(out var hPipeInRead, out var hPipeInWrite, nint.Zero, 0))
                throw PtyFailed($"CreatePipe(in) failed: {Marshal.GetLastWin32Error()}");
            if (!CreatePipe(out var hPipeOutRead, out var hPipeOutWrite, nint.Zero, 0))
            {
                CloseHandle(hPipeInRead);
                CloseHandle(hPipeInWrite);
                throw PtyFailed($"CreatePipe(out) failed: {Marshal.GetLastWin32Error()}");
            }

            var size = new COORD { X = cols, Y = rows };
            int hr = CreatePseudoConsole(size, hPipeInRead, hPipeOutWrite, 0, out var hPC);
            CloseHandle(hPipeInRead);
            CloseHandle(hPipeOutWrite);

            if (hr != 0)
            {
                CloseHandle(hPipeInWrite);
                CloseHandle(hPipeOutRead);
                throw PtyFailed($"CreatePseudoConsole failed: 0x{hr:X8}");
            }

            nint attrList = nint.Zero;
            nint envBlock = nint.Zero;
            try
            {
                nint attrSize = 0;
                InitializeProcThreadAttributeList(nint.Zero, 1, 0, ref attrSize);
                attrList = Marshal.AllocHGlobal(attrSize);
                if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
                    throw PtyFailed($"InitializeProcThreadAttributeList failed: {Marshal.GetLastWin32Error()}");

                if (!UpdateProcThreadAttribute(
                    attrList, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, hPC, (nint)nint.Size, nint.Zero, nint.Zero))
                {
                    throw PtyFailed($"UpdateProcThreadAttribute failed: {Marshal.GetLastWin32Error()}");
                }

                var si = new STARTUPINFOEX();
                si.StartupInfo.cb = Unsafe.SizeOf<STARTUPINFOEX>();
                // Set STARTF_USESTDHANDLES with null std handles so Windows does not copy
                // redirected parent pipes into the child PEB instead of binding to the ConPTY.
                si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
                si.lpAttributeList = attrList;

                var env = BuildEnvironment();
                var envSb = new StringBuilder();
                foreach (var kv in env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    envSb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
                envSb.Append('\0');
                var envBytes = Encoding.Unicode.GetBytes(envSb.ToString());
                envBlock = Marshal.AllocHGlobal(envBytes.Length);
                Marshal.Copy(envBytes, 0, envBlock, envBytes.Length);

                // Win32 CreateProcessW may mutate lpCommandLine in place when lpApplicationName is null,
                // so never pin an immutable managed string directly: copy into a fresh NUL-terminated buffer.
                var cmdLine = shell.Contains(' ') ? $"\"{shell}\"" : shell;
                var cmdBuf = new char[cmdLine.Length + 1];
                cmdLine.CopyTo(cmdBuf);
                cmdBuf[cmdLine.Length] = '\0';
                PROCESS_INFORMATION pi;
                bool created;
                unsafe
                {
                    fixed (char* cmdPtr = cmdBuf)
                    {
                        created = CreateProcessW(
                            null,
                            cmdPtr,
                            nint.Zero,
                            nint.Zero,
                            false,
                            EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT,
                            envBlock,
                            cwd,
                            in si,
                            out pi);
                    }
                }
                if (!created)
                {
                    throw PtyFailed($"CreateProcessW failed: {Marshal.GetLastWin32Error()}");
                }

                CloseHandle(pi.hThread);

                // Attach the freshly created shell (still suspended-free, not yet spawned children)
                // to a kill-on-close job so its grandchildren die with the terminal or the host.
                ProcessTreeGuard? treeGuard = null;
                try
                {
                    using var shellProcess = Process.GetProcessById(pi.dwProcessId);
                    treeGuard = ProcessTreeGuard.TryAttach(shellProcess);
                }
                catch
                {
                    // Best-effort: a shell that already exited needs no guard.
                }

                return new WindowsConPtySession(
                    ptyId,
                    cwd,
                    hPC,
                    pi.hProcess,
                    treeGuard,
                    new SafeFileHandle(hPipeInWrite, ownsHandle: true),
                    new SafeFileHandle(hPipeOutRead, ownsHandle: true),
                    onData,
                    onExit);
            }
            catch
            {
                ClosePseudoConsole(hPC);
                CloseHandle(hPipeInWrite);
                CloseHandle(hPipeOutRead);
                throw;
            }
            finally
            {
                if (attrList != nint.Zero)
                {
                    DeleteProcThreadAttributeList(attrList);
                    Marshal.FreeHGlobal(attrList);
                }
                if (envBlock != nint.Zero)
                    Marshal.FreeHGlobal(envBlock);
            }
        }

        public void Write(byte[] bytes)
        {
            if (Volatile.Read(ref _closed) != 0)
                return;
            lock (_writeGate)
            {
                if (Volatile.Read(ref _closed) != 0)
                    return;
                _inStream.Write(bytes, 0, bytes.Length);
                _inStream.Flush();
            }
        }

        public void Resize(ushort cols, ushort rows)
        {
            if (Volatile.Read(ref _closed) != 0)
                return;
            lock (_hpcGate)
            {
                if (_hPC == nint.Zero || Volatile.Read(ref _closed) != 0)
                    return;
                ResizePseudoConsole(_hPC, new COORD { X = (short)cols, Y = (short)rows });
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
                return;

            bool addedRef = false;
            try
            {
                if (!_processHandle.IsClosed)
                {
                    _processHandle.DangerousAddRef(ref addedRef);
                    if (addedRef)
                        TerminateProcess(_processHandle.DangerousGetHandle(), 1);
                }
            }
            catch
            {
            }
            finally
            {
                if (addedRef)
                    _processHandle.DangerousRelease();
            }

            CleanupResources();
        }

        private void CleanupResources()
        {
            nint hpc;
            lock (_hpcGate)
            {
                hpc = _hPC;
                _hPC = nint.Zero;
            }
            if (hpc != nint.Zero)
            {
                try { ClosePseudoConsole(hpc); } catch { }
            }
            try { _inStream.Dispose(); } catch { }
            try { _outStream.Dispose(); } catch { }

            // Closing the job (kill-on-close) reaps every descendant that the TerminateProcess above
            // left behind: editors, language servers, `node`/`dotnet` grandchildren of the shell.
            _treeGuard?.Dispose();
            try { _processHandle.Dispose(); } catch { }
        }

        private void ReadLoop()
        {
            var buf = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
            var pending = new List<byte>(256);
            try
            {
                while (Volatile.Read(ref _closed) == 0)
                {
                    int n = _outStream.Read(buf, 0, ReadBufferSize);
                    if (n <= 0)
                        break;
                    var text = DecodeUtf8Streaming(ref pending, buf.AsSpan(0, n), flush: false);
                    if (!string.IsNullOrEmpty(text))
                    {
                        var seq = Interlocked.Increment(ref _chunkSeq);
                        _onData(_ptyId, seq, text);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                var tail = DecodeUtf8Streaming(ref pending, ReadOnlySpan<byte>.Empty, flush: true);
                if (!string.IsNullOrEmpty(tail))
                {
                    var seq = Interlocked.Increment(ref _chunkSeq);
                    _onData(_ptyId, seq, tail);
                }
                ArrayPool<byte>.Shared.Return(buf);
            }
        }

        private void WaitLoop()
        {
            int? exitCode = null;
            bool addedRef = false;
            try
            {
                if (!_processHandle.IsClosed)
                {
                    _processHandle.DangerousAddRef(ref addedRef);
                    if (addedRef)
                    {
                        var handle = _processHandle.DangerousGetHandle();
                        WaitForSingleObject(handle, INFINITE);
                        if (GetExitCodeProcess(handle, out uint code))
                            exitCode = unchecked((int)code);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (addedRef)
                    _processHandle.DangerousRelease();

                bool wasAlreadyClosed = Interlocked.Exchange(ref _closed, 1) != 0;
                CleanupResources();
                if (!wasAlreadyClosed)
                    _onExit(_ptyId, exitCode);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct COORD
        {
            public short X;
            public short Y;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct STARTUPINFO
        {
            public int cb;
            public nint lpReserved;
            public nint lpDesktop;
            public nint lpTitle;
            public int dwX, dwY, dwXSize, dwYSize;
            public int dwXCountChars, dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public nint lpReserved2;
            public nint hStdInput;
            public nint hStdOutput;
            public nint hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public nint lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROCESS_INFORMATION
        {
            public nint hProcess;
            public nint hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        // ---- Windows ConPTY bindings (source-generated, NativeAOT-safe) ----
        // Win32 BOOL returns are 4-byte ints, hence [return: MarshalAs(UnmanagedType.Bool)].
        // All structs above are blittable and match the native headers byte-for-byte
        // (regression-tested by Win32InteropLayoutTests).

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CreatePipe(out nint hReadPipe, out nint hWritePipe, nint lpPipeAttributes, int nSize);

        [LibraryImport("kernel32.dll", EntryPoint = "CreatePseudoConsole", SetLastError = true)]
        private static partial int CreatePseudoConsole(COORD size, nint hInput, nint hOutput, uint dwFlags, out nint phPC);

        [LibraryImport("kernel32.dll", EntryPoint = "ResizePseudoConsole", SetLastError = true)]
        private static partial int ResizePseudoConsole(nint hPC, COORD size);

        [LibraryImport("kernel32.dll", EntryPoint = "ClosePseudoConsole", SetLastError = true)]
        private static partial void ClosePseudoConsole(nint hPC);

        [LibraryImport("kernel32.dll", EntryPoint = "InitializeProcThreadAttributeList", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool InitializeProcThreadAttributeList(nint lpAttributeList, int dwAttributeCount, int dwFlags, ref nint lpSize);

        [LibraryImport("kernel32.dll", EntryPoint = "UpdateProcThreadAttribute", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool UpdateProcThreadAttribute(nint lpAttributeList, uint dwFlags, nint attribute, nint lpValue, nint cbSize, nint lpPreviousValue, nint lpReturnSize);

        [LibraryImport("kernel32.dll", EntryPoint = "DeleteProcThreadAttributeList", SetLastError = true)]
        private static partial void DeleteProcThreadAttributeList(nint lpAttributeList);

        [LibraryImport("kernel32.dll", EntryPoint = "CreateProcessW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static unsafe partial bool CreateProcessW(
            string? lpApplicationName,
            char* lpCommandLine,
            nint lpProcessAttributes,
            nint lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            nint lpEnvironment,
            string? lpCurrentDirectory,
            in STARTUPINFOEX lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [LibraryImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
        private static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

        [LibraryImport("kernel32.dll", EntryPoint = "GetExitCodeProcess", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

        [LibraryImport("kernel32.dll", EntryPoint = "TerminateProcess", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool TerminateProcess(nint hProcess, uint uExitCode);

        [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint hObject);
    }
}
