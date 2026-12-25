using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ZCode.Services;

/// <summary>
/// Cross-platform single-instance guard with argument handoff.
/// <para>
/// Arbitration is an exclusive lock file under the per-user application data directory (no
/// platform-specific named mutex). The primary instance listens on a loopback TCP port recorded
/// next to the lock file; a secondary instance forwards its command line (typically a
/// <c>zcode://</c> deep link) and exits. No Linux-only paths and no shell commands are involved.
/// </para>
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly FileStream _lock;
    private readonly string _portFile;
    private readonly TcpListener? _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Queue<string> _pending = new();
    private readonly object _gate = new();
    private Action<string>? _handler;
    private int _disposed;

    private SingleInstance(FileStream lockFile, string portFile, TcpListener? listener)
    {
        _lock = lockFile;
        _portFile = portFile;
        _listener = listener;
    }

    /// <summary>Deep-link/command messages received from later instances (primary only).</summary>
    public void SetHandler(Action<string> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        List<string> pending;
        lock (_gate)
        {
            _handler = handler;
            pending = [.. _pending];
            _pending.Clear();
        }

        foreach (var message in pending) handler(message);
    }

    /// <summary>
    /// Try to become the primary instance. Returns false when another instance owns the profile;
    /// in that case <paramref name="message"/> (when non-empty) is forwarded to it first.
    /// </summary>
    public static bool TryAcquire(string directory, string? message, out SingleInstance? instance)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        instance = null;
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, "instance.lock");
        var portFile = Path.Combine(directory, "instance.port");

        FileStream stream;
        try
        {
            stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            Forward(portFile, message);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            Forward(portFile, message);
            return false;
        }

        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            File.WriteAllText(portFile, ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
        }
        catch (SocketException)
        {
            // A locked-down environment may forbid loopback listeners: stay primary, skip handoff.
            listener?.Stop();
            listener = null;
        }

        var single = new SingleInstance(stream, portFile, listener);
        single.StartAccepting();
        instance = single;
        return true;
    }

    private static void Forward(string portFile, string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (File.Exists(portFile) &&
                    int.TryParse(File.ReadAllText(portFile).Trim(), out var port))
                {
                    using var client = new TcpClient();
                    client.Connect(IPAddress.Loopback, port);
                    using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false));
                    writer.WriteLine(message.ReplaceLineEndings(" "));
                    writer.Flush();
                    return;
                }
            }
            catch (SocketException)
            {
                // Primary not listening yet.
            }
            catch (IOException)
            {
            }

            Thread.Sleep(100);
        }
    }

    private void StartAccepting()
    {
        if (_listener is null) return;
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
                            var line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(line)) Dispatch(line);
                        }
                        catch (Exception) when (_cts.IsCancellationRequested)
                        {
                        }
                        catch (IOException)
                        {
                        }
                    }
                });
            }
        });
    }

    private void Dispatch(string message)
    {
        Action<string>? handler;
        lock (_gate)
        {
            handler = _handler;
            if (handler is null)
            {
                _pending.Enqueue(message);
                return;
            }
        }

        handler(message);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _listener?.Stop();
        try
        {
            if (File.Exists(_portFile)) File.Delete(_portFile);
        }
        catch (IOException)
        {
        }

        _cts.Dispose();
        _lock.Dispose();
    }
}
