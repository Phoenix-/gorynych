using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class InstanceLockTests
{
    static Mutex NoLegacy() => throw new IOException("simulated unavailable legacy mutex");
    static Func<Mutex>? Legacy => OperatingSystem.IsWindows() ? null : NoLegacy;

    [TestMethod]
    public void CompetingHolderWaitsUntilRelease()
    {
        var pipe = Path.Combine(TestDirs.New(), "socket"); var name = "gorynych-lock-test-" + Guid.NewGuid().ToString("N");
        using var first = InstanceLock.Create(name, pipe + ".lock", legacyFactory: Legacy);
        Assert.IsTrue(first.TryAcquire(TimeSpan.Zero));
        bool acquired = true, observedHeld = false;
        var thread = new Thread(() => { using var other = InstanceLock.Create(name, pipe + ".lock", legacyFactory: Legacy); acquired = other.TryAcquire(TimeSpan.Zero); observedHeld = InstanceLock.IsHeld(name, pipe + ".lock", legacyFactory: Legacy); });
        thread.Start(); thread.Join();
        Assert.IsFalse(acquired); Assert.IsTrue(observedHeld);
        first.Dispose();
        using var next = InstanceLock.Create(name, pipe + ".lock", legacyFactory: Legacy);
        Assert.IsTrue(next.TryAcquire(TimeSpan.Zero)); next.Release();
    }

    [TestMethod]
    public void UnsafeSymlinkAndUnenforcedLockAreRejected()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = TestDirs.New(); var target = Path.Combine(dir, "target"); var link = Path.Combine(dir, "link.lock");
        File.WriteAllText(target, "untouched"); File.CreateSymbolicLink(link, target);
        using var candidate = InstanceLock.Create("test-" + Guid.NewGuid().ToString("N"), link, legacyFactory: NoLegacy);
        StringAssert.Contains(Assert.ThrowsExactly<IOException>(() => candidate.TryAcquire(TimeSpan.Zero)).Message, "safely open");
        Assert.AreEqual("untouched", File.ReadAllText(target));
        var unlocked = Path.Combine(dir, "unlocked.lock"); File.WriteAllText(unlocked, "");
        StringAssert.Contains(Assert.ThrowsExactly<IOException>(() => InstanceLock.VerifyEnforced(unlocked)).Message, "not enforced");
    }

    [TestMethod]
    public void HostWaitsForBriefProbeAndLegacyFailureIsTolerated()
    {
        var pipe = OperatingSystem.IsWindows() ? "host-probe-" + Guid.NewGuid().ToString("N") : Path.Combine(TestDirs.New(), "socket");
        using var probe = InstanceLock.Host(pipe, "kimi", legacyFactory: Legacy);
        Assert.IsTrue(probe.TryAcquire(TimeSpan.Zero));
        bool acquired = false;
        var worker = new Thread(() => { using var host = InstanceLock.Host(pipe, "kimi", legacyFactory: Legacy); acquired = host.TryAcquire(TimeSpan.FromSeconds(2)); if (acquired) host.Release(); });
        worker.Start(); Thread.Sleep(150); probe.Release(); worker.Join();
        Assert.IsTrue(acquired);
    }

    [TestMethod]
    public async Task DifferentEnvironmentsStillShareTheEndpointLock()
    {
        var root = TestDirs.New(); var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
        var pipe = OperatingSystem.IsWindows() ? "instance-lock-" + Guid.NewGuid().ToString("N") : Path.Combine(root, "socket");
        Process Start(string environment)
        {
            var runtime = Path.Combine(root, environment); Directory.CreateDirectory(runtime);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--pipe", pipe, "--data", data, "--hosts", "off", "--no-peers"]) { UseShellExecute = false, CreateNoWindow = true };
            info.Environment["XDG_RUNTIME_DIR"] = runtime; info.Environment["HOME"] = runtime;
            return Process.Start(info)!;
        }
        using var owner = Start("desktop"); Process? competitor = null;
        try
        {
            await using var connection = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(20));
            Assert.IsNotNull(connection);
            competitor = Start("ssh");
            await competitor.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Assert.AreEqual(3, competitor.ExitCode);
            owner.Kill(entireProcessTree: true); await owner.WaitForExitAsync();
            using var next = InstanceLock.Service(pipe, Legacy);
            Assert.IsTrue(next.TryAcquire(TimeSpan.FromSeconds(2))); next.Release();
        }
        finally
        {
            if (competitor is not null) { if (!competitor.HasExited) { competitor.Kill(entireProcessTree: true); await competitor.WaitForExitAsync(); } competitor.Dispose(); }
            if (!owner.HasExited) { owner.Kill(entireProcessTree: true); await owner.WaitForExitAsync(); }
        }
    }
}
