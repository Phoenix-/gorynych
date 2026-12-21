using System.Diagnostics;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class HostStopWatchdogTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task KillsOnlyMatchingProcess(bool matches)
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The watchdog uses Windows process handles and jobs.");
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 30 127.0.0.1")
            : new ProcessStartInfo("/bin/sleep", "30");
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        using var process = Process.Start(info)!;
        try
        {
            var start = AgentHost.ProcessStartedAt(process.Id);
            Assert.IsNotNull(start);
            await HostStopWatchdog.WatchAsync(process.Id, matches ? start : start + "different", "test", TimeSpan.FromMilliseconds(200));
            if (matches) await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(matches, process.HasExited);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
        }
    }
}
