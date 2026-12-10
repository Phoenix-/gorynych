using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Gorynych.Service;

/// <summary>One process at a time for a per-user instance name.</summary>
internal sealed partial class InstanceLock : IDisposable
{
    readonly Mutex? mutex;
    FileStream? stream;
    readonly string? path;
    bool held;
    InstanceLock(Mutex mutex) => this.mutex = mutex;
    InstanceLock(string path) => this.path = path;

    internal static InstanceLock Create(string name, bool scoped = true, string? directory = null)
    {
        if (OperatingSystem.IsWindows())
            return new InstanceLock(scoped ? new Mutex(false, name, new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }) : new Mutex(false, name));
        var disabled = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
        if (FileLockingDisabled(disabled))
            throw new InvalidOperationException("DOTNET_SYSTEM_IO_DISABLEFILELOCKING disables instance locks; unset it before starting Gorynych");
        var dir = directory ?? LockDirectory(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), Environment.GetEnvironmentVariable("HOME"));
        var file = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))) + ".lock";
        return new InstanceLock(Path.Combine(dir, file));
    }

    internal bool TryAcquire(TimeSpan timeout)
    {
        if (mutex is not null)
        {
            try { return held = mutex.WaitOne(timeout); }
            catch (AbandonedMutexException) { return held = true; }
        }
        var until = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            try { stream = new FileStream(path!, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); return held = true; }
            catch (IOException) when (until.Elapsed < timeout) { Thread.Sleep(20); }
            catch (IOException) { return false; }
        } while (true);
    }

    internal static bool IsHeld(string name, bool scoped = true, string? directory = null)
    {
        using var candidate = Create(name, scoped, directory);
        if (!candidate.TryAcquire(TimeSpan.Zero)) return true;
        candidate.Release();
        return false;
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static string LockDirectory(string? runtime, string? home)
    {
        const UnixFileMode own = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        try
        {
            if (runtime is { Length: > 0 } && Directory.Exists(runtime) && DirectoryIdentity.Owner(runtime) == GetEuid() && File.GetUnixFileMode(runtime) == own)
                return EnsureDirectory(Path.Combine(runtime, "gorynych"), own);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (string.IsNullOrEmpty(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) throw new IOException("No home directory is available for Gorynych instance locks");
        return EnsureDirectory(Path.Combine(home, ".cache", "gorynych", "locks"), own);
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    static string EnsureDirectory(string path, UnixFileMode own)
    {
        Directory.CreateDirectory(path, own);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException($"Instance lock directory is a link: {path}");
        if (DirectoryIdentity.Owner(path) != GetEuid()) throw new UnauthorizedAccessException($"Instance lock directory is not owned by this user: {path}");
        if (File.GetUnixFileMode(path) != own) File.SetUnixFileMode(path, own);
        if (File.GetUnixFileMode(path) != own) throw new UnauthorizedAccessException($"Cannot secure instance lock directory: {path}");
        return path;
    }

    internal static bool FileLockingDisabled(string? value) => value is not null && value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEuid();
    internal void Release()
    {
        if (!held) return;
        if (mutex is not null) mutex.ReleaseMutex();
        stream?.Dispose(); stream = null; held = false;
    }
    public void Dispose()
    {
        if (held && mutex is not null)
            try { mutex.ReleaseMutex(); } catch (ApplicationException) { } // An async owner may have resumed on another thread.
        stream?.Dispose(); mutex?.Dispose(); held = false;
    }
}
