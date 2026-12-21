using System.Diagnostics;
using System.Globalization;

namespace Gorynych.Service;

internal static class HostStopWatchdog
{
    internal static void Arm(int pid, string? started, string name) =>
        _ = WatchAsync(pid, started, name, TimeSpan.FromSeconds(20));

    internal static async Task WatchAsync(int pid, string? started, string name, TimeSpan grace)
    {
        if (pid <= 0 || pid == Environment.ProcessId || started is null) return;
        // Only Windows provides both a stable process handle and a kill-on-close job here.
        // On Unix a PID signal can race reuse, and killing the host leaves its process group.
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var process = Process.GetProcessById(pid);
            _ = process.SafeHandle; // Pin the process identity before inspecting or terminating it.
            if (process.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) != started) return;
            try { await process.WaitForExitAsync().WaitAsync(grace); return; }
            catch (TimeoutException) { }
            if (process.HasExited || process.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) != started) return;
            ServiceLog.Warn($"{name}: host process {pid} did not exit after stop; killing it");
            process.Kill(entireProcessTree: false);
        }
        catch (ArgumentException) { }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or UnauthorizedAccessException)
        { ServiceLog.Warn($"{name}: could not stop host process {pid}: {e.Message}"); }
    }
}
