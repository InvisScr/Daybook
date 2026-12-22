using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Daybook.Services;

/// <summary>
/// Keeps one copy of Daybook running per install. A second launch asks the
/// running copy to bring its window forward and then exits.
///
/// Two parts, because they fail in different ways:
/// <list type="bullet">
/// <item>An exclusive lock on a file decides who is first. The kernel drops it
/// when the process dies however it dies, so a crash never leaves a stale
/// lock that stops Daybook starting.</item>
/// <item>A Unix socket carries the "show yourself" request. Its file can be
/// left behind by a crash, so it is only ever trusted by whoever holds the
/// lock, who deletes and recreates it.</item>
/// </list>
///
/// Keyed on the install directory, not the data directory: storage can be
/// moved while the app runs, which would leave a data-keyed lock guarding the
/// old location. Separate installs (a portable copy beside a development build)
/// already keep separate data and stay independent.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const string ActivateMessage = "activate\n";

    private readonly FileStream? _lock;
    private readonly Socket? _listener;
    private readonly string _socketPath;
    private volatile bool _disposed;

    private SingleInstance(FileStream? lockFile, Socket? listener, string socketPath)
    {
        _lock = lockFile;
        _listener = listener;
        _socketPath = socketPath;
    }

    /// <summary>
    /// Becomes the running instance, or returns null after asking the one
    /// already running to show itself. Anything unexpected (no runtime
    /// directory, sockets unavailable) also becomes the running instance:
    /// failing to start is far worse than a second window.
    /// </summary>
    public static SingleInstance? Acquire(string installDirectory)
    {
        string lockPath, socketPath;
        try
        {
            (lockPath, socketPath) = PathsFor(installDirectory);
            PrivateFile.Check(lockPath);
        }
        catch (Exception)
        {
            return Unguarded();
        }

        FileStream? lockFile;
        try
        {
            // FileShare.None is an flock(LOCK_EX | LOCK_NB) on Unix.
            lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            // Held by a running instance.
            lockFile = null;
        }
        catch (Exception)
        {
            return Unguarded();
        }

        if (lockFile is null)
        {
            // The first instance may be between taking the lock and listening;
            // give it a moment rather than starting a second copy.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                if (TrySendActivate(socketPath)) return null;
                Thread.Sleep(100);
            }

            // The holder never answered — hung, or not Daybook. Exiting would
            // leave the user with nothing on screen and no explanation.
            Console.WriteLine("Another Daybook holds the instance lock but did not respond; starting anyway.");
            return Unguarded();
        }

        try
        {
            // Left by a crashed instance; ours now, since we hold the lock.
            File.Delete(socketPath);
            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            listener.Listen(4);
            return new SingleInstance(lockFile, listener, socketPath);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not listen for other launches: {ex.Message}");
            return new SingleInstance(lockFile, null, socketPath);
        }
    }

    /// <summary>
    /// Starts calling <paramref name="activate"/> (on a background thread) each
    /// time another launch asks this one to show itself.
    /// </summary>
    public void Listen(Action activate)
    {
        var listener = _listener;
        if (listener is null) return;

        var thread = new Thread(() =>
        {
            while (!_disposed)
            {
                try
                {
                    using var client = listener.Accept();
                    client.ReceiveTimeout = 2000;
                    var buffer = new byte[64];
                    var read = client.Receive(buffer);
                    if (Encoding.ASCII.GetString(buffer, 0, read) == ActivateMessage)
                    {
                        activate();
                        client.Send("ok\n"u8.ToArray());
                    }
                }
                catch (Exception)
                {
                    // Disposal closes the listener and lands here; anything
                    // else is one bad connection, not a reason to stop.
                }
            }
        })
        {
            IsBackground = true,
            Name = "Daybook single-instance listener",
        };
        thread.Start();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _listener?.Dispose(); } catch (Exception) { }
        try { if (_listener is not null) File.Delete(_socketPath); } catch (Exception) { }
        try { _lock?.Dispose(); } catch (Exception) { }
    }

    private static SingleInstance Unguarded() => new(null, null, "");

    private static bool TrySendActivate(string socketPath)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            socket.ReceiveTimeout = 2000;
            socket.Send(Encoding.ASCII.GetBytes(ActivateMessage));
            var buffer = new byte[16];
            return socket.Receive(buffer) > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Per-user runtime directory where there is one (private, and cleared at
    /// logout), otherwise a per-user directory under the temp root. The install
    /// directory is hashed so the socket path stays under the 108-byte limit.
    /// </summary>
    internal static (string Lock, string Socket) PathsFor(string installDirectory)
    {
        var normalized = Path.GetFullPath(installDirectory)
            .TrimEnd(Path.DirectorySeparatorChar);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16].ToLowerInvariant();

        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        string dir;
        if (!string.IsNullOrEmpty(runtime) && PrivateFile.IsPrivateDirectory(runtime))
        {
            dir = runtime;
        }
        else
        {
            dir = Path.Combine(Path.GetTempPath(), $"daybook-{Environment.UserName}");
            VaultFileIo.CreateRestrictedDirectory(dir);
            if (!PrivateFile.IsPrivateDirectory(dir)) throw new IOException("Unsafe instance directory.");
        }

        return (Path.Combine(dir, $"daybook-{hash}.lock"), Path.Combine(dir, $"daybook-{hash}.sock"));
    }
}
