using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Gorynych.Service;

/// <summary>Excludes other instances at the endpoint and, where possible, older builds.</summary>
internal sealed partial class InstanceLock : IDisposable
{
    readonly Mutex? mutex;
    readonly string? path;
    SafeFileHandle? file;
    bool heldMutex;
    static int warned;
    InstanceLock(Mutex? mutex, string? path) { this.mutex = mutex; this.path = path; }

    // TMPDIR is expected to be local, like the Unix-domain socket itself.
    internal static string SocketPath(string pipe) => Path.IsPathRooted(pipe) ? pipe : Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipe);
    internal static string HostPath(string pipe, string adapter, string slot)
    {
        if (adapter.IndexOfAny(['/', '\0']) >= 0 || slot.IndexOfAny(['/', '\0']) >= 0)
            throw new ArgumentException("Invalid host lock name");
        return SocketPath(pipe) + ".host." + adapter + (slot.Length == 0 ? "" : "." + slot) + ".lock";
    }
    internal static InstanceLock Service(string pipe, Func<Mutex>? legacyFactory = null) =>
        Create("Gorynych.Service." + pipe, SocketPath(pipe) + ".lock", true, legacyFactory);
    internal static InstanceLock Host(string pipe, string adapter, string slot = "", Func<Mutex>? legacyFactory = null) =>
        Create(Hosts.HostNames.Mutex(pipe, adapter, slot), OperatingSystem.IsWindows() ? "" : HostPath(pipe, adapter, slot), true, legacyFactory);
    internal static InstanceLock Peer(string dataDirectory, string legacyName, Func<Mutex>? legacyFactory = null) =>
        Create(legacyName, Path.Combine(dataDirectory, ".peer-configuration.lock"), false, legacyFactory);

    internal static InstanceLock Create(string name, string unixPath, bool scoped = true, Func<Mutex>? legacyFactory = null)
    {
        Mutex? legacy;
        try { legacy = legacyFactory?.Invoke() ?? (scoped ? new Mutex(false, name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }) : new Mutex(false, name)); }
        catch (Exception e) when (!OperatingSystem.IsWindows())
        {
            WarnLegacy(e);
            legacy = null;
        }
        return new InstanceLock(legacy, OperatingSystem.IsWindows() ? null : unixPath);
    }

    internal bool TryAcquire(TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            if (mutex is not null)
            {
                try { heldMutex = mutex.WaitOne(TimeSpan.Zero); }
                catch (AbandonedMutexException) { heldMutex = true; }
                if (!heldMutex) { if (timer.Elapsed >= timeout) return false; Thread.Sleep(20); continue; }
            }
            if (path is null) return true;
            try
            {
                file = OpenSecure(path);
                var result = Flock(file, 2 | 4); // LOCK_EX | LOCK_NB
                if (result != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    file.Dispose(); file = null; ReleaseMutex();
                    if (error is not (11 or 35)) throw new IOException($"Cannot lock '{path}' (errno {error})");
                    if (timer.Elapsed >= timeout) return false;
                    Thread.Sleep(20); continue;
                }
                VerifyEnforced(path);
                return true;
            }
            catch { file?.Dispose(); file = null; ReleaseMutex(); throw; }
        } while (true);
    }

    internal static void VerifyEnforced(string path)
    {
        try
        {
            using var second = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException) { return; }
        throw new IOException($"File locking is not enforced for '{path}'; refusing to start");
    }

    static SafeFileHandle OpenSecure(string path)
    {
        // open(2) constants differ on Darwin; O_NOFOLLOW rejects a pre-created symlink.
        var flags = OperatingSystem.IsMacOS() ? 2 | 0x200 | 0x100 | 0x1000000 : 2 | 0x40 | 0x20000 | 0x80000;
        var fd = Open(path, flags, 0x180); // O_RDWR | O_CREAT | O_NOFOLLOW | O_CLOEXEC, 0600
        if (fd < 0) throw new IOException($"Cannot safely open instance lock '{path}' (errno {Marshal.GetLastPInvokeError()})");
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            var info = DirectoryIdentity.OpenFileInfo(handle);
            if ((info.Mode & 0xF000) != 0x8000 || info.Owner != GetEuid())
                throw new IOException($"Instance lock '{path}' is not a regular file owned by this user");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal static bool IsHeld(string name, string unixPath, bool scoped = true, Func<Mutex>? legacyFactory = null)
    {
        if (OperatingSystem.IsWindows())
        {
            var exists = scoped ? Mutex.TryOpenExisting(name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out var win) : Mutex.TryOpenExisting(name, out win);
            win?.Dispose(); return exists;
        }
        // A live legacy named mutex counts even if its owner has not acquired our file lock.
        try
        {
            var found = scoped ? Mutex.TryOpenExisting(name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out var legacy) : Mutex.TryOpenExisting(name, out legacy);
            if (found) { legacy!.Dispose(); return true; }
        }
        catch (Exception e)
        { WarnLegacy(e); }
        using var candidate = Create(name, unixPath, scoped, legacyFactory);
        if (!candidate.TryAcquire(TimeSpan.Zero)) return true;
        candidate.Release(); return false;
    }

    static void WarnLegacy(Exception error)
    {
        if (Interlocked.Exchange(ref warned, 1) != 0) return;
        var message = "Legacy instance mutex unavailable; using the endpoint lock: " + error.Message;
        try { ServiceLog.Warn(message); } catch (Exception) { }
        if (!ServiceLog.Console) try { Console.Error.WriteLine("gorynych: " + message); } catch (Exception) { }
    }

    void ReleaseMutex()
    {
        if (!heldMutex) return;
        try { mutex!.ReleaseMutex(); } catch (ApplicationException) { }
        heldMutex = false;
    }
    internal void Release() { file?.Dispose(); file = null; ReleaseMutex(); }
    public void Dispose() { Release(); mutex?.Dispose(); }

    [LibraryImport("libc", EntryPoint = "geteuid")] private static partial uint GetEuid();
    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] private static partial int Open(string path, int flags, int mode);
    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)] private static partial int Flock(SafeFileHandle fd, int operation);
}
