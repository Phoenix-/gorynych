using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Gorynych.Service;

/// <summary>Persistent, exclusive lock files inside the protected service data folder.</summary>
internal static class UnixFileLock
{
    internal static string SocketPath(string pipe) => Path.IsPathRooted(pipe) ? pipe : Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipe);
    // Lengths are UTF-8 byte lengths, so arbitrary field contents cannot collide.
    static string Key(params string[] fields) => string.Concat(fields.Select(field => Encoding.UTF8.GetByteCount(field) + ":" + field));
    internal static string ServiceKey(string pipe) => Key("service", SocketPath(pipe));
    internal static string HostKey(string pipe, string adapter, string slot) => Key("host", SocketPath(pipe), adapter, slot);
    internal static string PeerKey => Key("peer-configuration");

    internal static string LockPath(string data, string key)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(data, "locks", hash + ".lock");
    }

    // Never unlink a lock file: another process may still hold its inode.
    internal static FileStream? Acquire(string data, string key, TimeSpan timeout, Action? waiting = null)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var directory = Path.Combine(data, "locks");
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = LockPath(data, key);
        var timer = Stopwatch.StartNew();
        bool notified = false;
        while (true)
        {
            FileStream file;
            try { file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when (error.HResult is 11 or 35) // EAGAIN / EWOULDBLOCK on Linux / macOS
            {
                if (timer.Elapsed >= timeout) return null;
                if (!notified) { waiting?.Invoke(); notified = true; }
                Thread.Sleep(40);
                continue;
            }
            try { VerifyEnforced(path); return file; }
            catch { file.Dispose(); throw; }
        }
    }

    internal static void VerifyEnforced(string path)
    {
        try { using var other = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when (error.HResult is 11 or 35) { return; }
        throw new IOException($"File locking is not enforced for '{path}'; refusing to start");
    }
}
