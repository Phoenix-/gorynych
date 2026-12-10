using System.Diagnostics;

namespace Gorynych.Service;

/// <summary>Persistent, exclusive lock files inside the protected service data folder.</summary>
internal static class UnixFileLock
{
    internal static string SocketPath(string pipe) => Path.IsPathRooted(pipe) ? pipe : Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipe);
    internal const string ServiceKey = "service";
    internal const string PeerKey = "peer-configuration";

    internal static string HostKey(string adapter, string slot)
    {
        if (!CommandLine.AdapterNames.Contains(adapter, StringComparer.Ordinal) || !ValidSlot(slot))
            throw new ArgumentException("Invalid host adapter or slot");
        return "host-" + adapter + (slot.Length == 0 ? "" : "-" + slot);
    }

    internal static bool ValidSlot(string slot)
    {
        if (slot.Length == 0) return true;
        var pieces = slot.Split('.');
        return pieces.Length <= 2 && pieces[^1].Length > 0 &&
            (pieces.Length == 1 || pieces[0].Length == 0 || pieces[0].All(Uri.IsHexDigit)) &&
            pieces[^1].All(Uri.IsHexDigit) && slot.Length <= 128;
    }

    internal static string LockPath(string data, string key) => Path.Combine(data, "locks", key + ".lock");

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
