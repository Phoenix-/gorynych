using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class InstanceLockTests
{
    [TestMethod]
    public void CompetingHolderWaitsUntilRelease()
    {
        var name = "gorynych-lock-test-" + Guid.NewGuid().ToString("N"); var dir = TestDirs.New();
        using var first = InstanceLock.Create(name, directory: dir);
        Assert.IsTrue(first.TryAcquire(TimeSpan.Zero));
        bool acquired = true, observedHeld = false;
        var thread = new Thread(() => { using var other = InstanceLock.Create(name, directory: dir); acquired = other.TryAcquire(TimeSpan.Zero); observedHeld = InstanceLock.IsHeld(name, directory: dir); });
        thread.Start(); thread.Join();
        Assert.IsFalse(acquired);
        Assert.IsTrue(observedHeld);
        first.Dispose();
        using var next = InstanceLock.Create(name, directory: dir);
        Assert.IsTrue(next.TryAcquire(TimeSpan.Zero)); next.Release();
    }

    [TestMethod]
    public void DisabledFileLockingIsRejected()
    {
        Assert.IsTrue(InstanceLock.FileLockingDisabled("1"));
        Assert.IsFalse(InstanceLock.FileLockingDisabled(null));
        Assert.IsFalse(InstanceLock.FileLockingDisabled("0"));
    }

    [TestMethod]
    public async Task DisabledFileLockingStopsThePeerCommand()
    {
        if (OperatingSystem.IsWindows()) return;
        var runtime = TestDirs.New(); var data = TestDirs.New();
        File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["peer", "list", "--data", data])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        info.Environment["XDG_RUNTIME_DIR"] = runtime;
        info.Environment["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1";
        info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
        using var process = Process.Start(info)!; var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreNotEqual(0, process.ExitCode);
            StringAssert.Contains(await error, "DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
    }

    [TestMethod]
    public void UnixLockDirectoryUsesOnlyValidRuntimeDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestDirs.New(); var home = Path.Combine(root, "home"); Directory.CreateDirectory(home);
        var runtime = Path.Combine(root, "runtime"); Directory.CreateDirectory(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var expected = Path.Combine(home, ".cache", "gorynych", "locks");
        Assert.AreEqual(expected, InstanceLock.LockDirectory(null, home));
        Assert.AreEqual(expected, InstanceLock.LockDirectory(Path.Combine(root, "missing"), home));
        Assert.AreEqual(Path.Combine(runtime, "gorynych"), InstanceLock.LockDirectory(runtime, home));
        File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
        Assert.AreEqual(expected, InstanceLock.LockDirectory(runtime, home));
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(expected));
    }

    [TestMethod]
    public async Task ProcessExitReleasesServiceLock()
    {
        var runtime = TestDirs.New(); var data = TestDirs.New(); var pipe = "instance-lock-" + Guid.NewGuid().ToString("N");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--pipe", pipe, "--data", data, "--hosts", "off", "--no-peers"]) { UseShellExecute = false, CreateNoWindow = true };
        info.Environment["XDG_RUNTIME_DIR"] = runtime;
        using var process = Process.Start(info)!;
        try
        {
            await using var connection = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(20));
            Assert.IsNotNull(connection);
            var dir = OperatingSystem.IsWindows() ? null : Path.Combine(runtime, "gorynych");
            Assert.IsTrue(InstanceLock.IsHeld("Gorynych.Service." + pipe, directory: dir));
            process.Kill(entireProcessTree: true); await process.WaitForExitAsync();
            await LinkHarness.Until(() => !InstanceLock.IsHeld("Gorynych.Service." + pipe, directory: dir), "instance lock released");
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
    }
}
