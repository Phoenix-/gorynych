using System.Runtime.InteropServices;

namespace Gorynych.Service;

/// <summary>Keep .NET named mutexes usable when an inherited Unix runtime directory is unusable.</summary>
internal static partial class MutexEnvironment
{
    static string? removed;
    static int warned;

    internal static void Prepare()
    {
        if (OperatingSystem.IsWindows() || !OperatingSystem.IsLinux()) return;
        var path = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(path) || Usable(path)) return;
        removed = path;
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
        if (UnsetEnv("XDG_RUNTIME_DIR") != 0)
            throw new IOException("Could not remove invalid XDG_RUNTIME_DIR from the native environment");
        Console.Error.WriteLine($"gorynych: info: removed XDG_RUNTIME_DIR '{ServiceLog.Field(path)}': it is missing, not a directory, or not writable and searchable");
    }

    // Follow symlinks, as the tested .NET 10 runtime does; access tests the current user.
    internal static bool Usable(string path) => Directory.Exists(path) && Access(path, 3) == 0; // W_OK | X_OK

    internal static bool IsFailure(Exception error) => error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException or TypeInitializationException;

    internal static string Describe(Exception error)
    {
        if (OperatingSystem.IsWindows()) return "named mutex unavailable: " + error.Message;
        var xdg = removed is not null ? $"removed invalid XDG_RUNTIME_DIR '{ServiceLog.Field(removed)}'" :
            $"XDG_RUNTIME_DIR='{ServiceLog.Field(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"))}'";
        return $"named mutex unavailable ({xdg}; the current uid may have no passwd entry or an inaccessible home path): {ServiceLog.ExceptionText(error)}. Set XDG_RUNTIME_DIR to a writable directory owned by the user, or create a user entry.";
    }

    internal static void Unknown(Exception error)
    {
        if (Interlocked.Exchange(ref warned, 1) == 0) ServiceLog.Warn("host status unknown: " + Describe(error));
    }

    [LibraryImport("libc", EntryPoint = "access", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string path, int mode);
    [LibraryImport("libc", EntryPoint = "unsetenv", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int UnsetEnv(string name);
}
