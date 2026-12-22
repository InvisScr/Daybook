using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Daybook.Services;

/// <summary>Private staging, atomic publication and checks for user-selected storage.</summary>
internal static class PrivateFile
{
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(20)] internal uint Owner;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
        [FieldOffset(144)] internal ulong Mount;
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatAt(int directory, string path, int flags, uint mask, out Stat stat);

    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc", EntryPoint = "pathconf")]
    private static extern nint PathConfig(string directory, int name);

    // statx can report a missing parent before examining an oversized leaf.
    // Use the nearest existing directory's filesystem limit, in bytes.
    internal static void CheckMissingNames(string directory, int longestName)
    {
        if (!OperatingSystem.IsLinux() || longestName == 0) return;
        const int pcNameMax = 3; // Linux _PC_NAME_MAX
        var limit = PathConfig(directory, pcNameMax);
        if (limit > 0 && longestName > limit)
            throw new PathTooLongException($"A storage name exceeds the {limit}-byte limit.");
    }
    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int flock(int fd, int operation);

    internal static bool IsPrivateDirectory(string path)
    {
        Check(path, directory: true);
        return Directory.Exists(path) && (!OperatingSystem.IsLinux()
            || (StatAt(-100, path, 0x100, 0x7ff, out var st) == 0
                && st.Owner == geteuid() && (st.Mode & 0x3f) == 0));
    }

    // A short advisory writer lease shared by all installs using this directory.
    public static IDisposable? Lease(string directory)
    {
        Check(directory, directory: true);
        if (!OperatingSystem.IsLinux()) return null;
        var fd = open(directory, 0x10000 | 0x20000 | 0x80000); // DIRECTORY, NOFOLLOW, CLOEXEC
        if (fd < 0) throw new IOException("Cannot open the storage directory.");
        var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)fd, true);
        if (flock(fd, 2 | 4) == 0) return handle; // EX | NB
        handle.Dispose();
        throw new IOException("Storage is busy. Retry when the other write finishes.");
    }

    // Enrollment and its settings commit share one set. Never reacquire an
    // exclusive flock through a second descriptor for the same directory.
    internal sealed class DirectoryLeases : IDisposable
    {
        private readonly Dictionary<string, IDisposable?> _held = new();

        internal DirectoryLeases(params string?[] directories)
        {
            try
            {
                foreach (var path in directories.OfType<string>().OrderBy(AppPaths.Normalize, StringComparer.Ordinal))
                    Include(path);
            }
            catch { Dispose(); throw; }
        }

        // Acquisition is nonblocking. A session may skip restoring a
        // position if another writer is publishing an order or an edit.
        internal void Include(string path)
        {
            Check(path, directory: true);
            var id = Identity(path) ?? throw new IOException("Storage unavailable.");
            if (!_held.ContainsKey(id)) _held.Add(id, Lease(path));
            Require(path);
        }

        internal bool Holds(string path) => Identity(path) is { } id && _held.ContainsKey(id);

        internal void Require(string path)
        {
            if (Identity(path) is not { } id || !_held.ContainsKey(id))
                throw new IOException("The storage directory changed. Review the selection.");
        }

        public void Dispose()
        {
            foreach (var lease in _held.Values) lease?.Dispose();
            _held.Clear();
        }
    }

    internal const int VaultLimit = 128 * 1024 * 1024;

    internal static byte[] Read(string path, int limit = VaultLimit)
    {
        using var input = OpenRead(path);
        var length = input.Length;
        if (length > limit) throw new InvalidDataException($"File exceeds the {limit}-byte safety limit.");
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new IOException("File changed during read.");
        return bytes;
    }

    internal static string ReadText(string path, int limit = 8 * 1024 * 1024) =>
        Decode(Read(path, limit));

    internal static string Decode(byte[] bytes) => Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static string? Identity(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        if (!OperatingSystem.IsLinux()) return Path.GetFullPath(directory);
        if (StatAt(-100, directory, 0, 0x17ff, out var st) != 0) return null;
        return $"{st.DeviceMajor}:{st.DeviceMinor}:{st.Mount}:{st.Inode}";
    }

    public static void Check(string path, bool directory = false)
    {
        var full = Path.GetFullPath(path);
        for (var part = full; part != null; part = Path.GetDirectoryName(part))
            if (new FileInfo(part).LinkTarget != null)
                throw new IOException($"Choose a location without symbolic links ({part}).");

        if (!OperatingSystem.IsLinux()) return;
        if (StatAt(-100, full, 0x100, 0x7ff, out var st) != 0)
        {
            if (Marshal.GetLastPInvokeError() == 2) return;
            throw new IOException($"Cannot verify {path}.");
        }
        if ((st.Mode & 0xf000) != (directory ? 0x4000 : 0x8000) || (!directory && st.Links != 1))
            throw new IOException($"Unexpected file type or hard link at {path}.");
    }

    public static void Write(string path, string text, bool replace = true) =>
        Write(path, stream => stream.Write(Encoding.UTF8.GetBytes(text)), replace);

    public static void Write(string path, Action<Stream> fill, bool replace = true, Action? beforePublish = null)
    {
        Check(path);
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, $".daybook-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var created = new FileStream(tmp, options);
        try
        {
            fill(created);
            created.Flush(true);
            created.Dispose();
            beforePublish?.Invoke();
            File.Move(tmp, path, replace);
        }
        finally
        {
            created.Dispose();
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    internal static FileStream OpenRead(string path)
    {
        Check(path);
        if (!OperatingSystem.IsLinux()) return File.OpenRead(path);

        // Do not follow a last-moment link or wait on a substituted FIFO.
        var fd = open(path, 0x800 | 0x20000 | 0x80000); // NONBLOCK, NOFOLLOW, CLOEXEC
        if (fd < 0) throw new IOException("Cannot open the selected file.");
        var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)fd, true);
        try
        {
            if (StatAt(fd, "", 0x1000, 0x7ff, out var st) != 0 || (st.Mode & 0xf000) != 0x8000
                || st.Links != 1 || StatAt(-100, path, 0x100, 0x7ff, out var current) != 0
                || current.Inode != st.Inode || current.DeviceMajor != st.DeviceMajor
                || current.DeviceMinor != st.DeviceMinor)
                throw new IOException("File changed during open.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    public static string Digest(string path)
    {
        using var input = OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }
}
