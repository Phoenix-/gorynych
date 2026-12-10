using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public class UnixFileLockTests
{
    [TestMethod]
    public void ServiceAndHostKeysCannotCollide()
    {
        var data = TestDirs.New();
        const string pipe = "named-pipe";
        var service = UnixFileLock.LockPath(data, UnixFileLock.ServiceKey(pipe + "|host|kimi|slot"));
        var host = UnixFileLock.LockPath(data, UnixFileLock.HostKey(pipe, "kimi", "slot"));
        Assert.AreNotEqual(service, host);
        Assert.AreNotEqual(UnixFileLock.HostKey(pipe, "a|b", "c"), UnixFileLock.HostKey(pipe, "a", "b|c"));
    }

    [TestMethod]
    public void SelfTestRejectsUnenforcedLock()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = TestDirs.New();
        var path = Path.Combine(data, "file"); File.WriteAllText(path, "");
        var error = Assert.ThrowsExactly<IOException>(() => UnixFileLock.VerifyEnforced(path));
        StringAssert.Contains(error.Message, "not enforced");
        using var owner = UnixFileLock.Acquire(data, "key", TimeSpan.Zero);
        Assert.IsNotNull(owner);
        UnixFileLock.VerifyEnforced(UnixFileLock.LockPath(data, "key"));
        Assert.IsNull(UnixFileLock.Acquire(data, "key", TimeSpan.Zero));
    }

    [TestMethod]
    public async Task HostRetriesWhenProbeBrieflyHoldsLock()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = TestDirs.New(); var pipe = "host-probe-" + Guid.NewGuid().ToString("N");
        var key = UnixFileLock.HostKey(pipe, "kimi", "slot");
        using var probe = UnixFileLock.Acquire(data, key, TimeSpan.Zero);
        Assert.IsNotNull(probe);
        Assert.IsTrue(HostNames.IsHeld(pipe, "kimi", "slot", data));
        var start = Task.Run(() => UnixFileLock.Acquire(data, key, TimeSpan.FromSeconds(2)));
        await Task.Delay(200);
        probe.Dispose();
        using var host = await start.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsNotNull(host);
    }

    [TestMethod]
    public void PeerListDoesNotCreateAbsentFolder()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = Path.Combine(TestDirs.New(), "absent");
        var line = CommandLine.Parse(["peer", "list", "--data", data]);
        Assert.AreEqual(0, PeerCommand.Manage(line));
        Assert.IsFalse(Directory.Exists(data));
    }

    [TestMethod]
    public async Task ServicesExcludeOthersAndReleaseOnExit()
    {
        if (OperatingSystem.IsWindows()) return;
        var firstData = TestDirs.New(); var secondData = TestDirs.New();
        var pipe = "file-lock-" + Guid.NewGuid().ToString("N");
        Process Start(string data)
        {
            var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", data, "--pipe", pipe, "--hosts", "off"])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
            return Process.Start(info)!;
        }
        async Task Ready(Process process)
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < until && !process.HasExited)
            {
                await using var connection = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromMilliseconds(300));
                if (connection is not null) return;
                await Task.Delay(50);
            }
            Assert.Fail("service did not open its isolated pipe");
        }
        using var owner = Start(firstData); Process? same = null; Process? different = null; Process? next = null;
        var ownerError = owner.StandardError.ReadToEndAsync();
        try
        {
            await Ready(owner);
            different = Start(secondData); var differentError = different.StandardError.ReadToEndAsync();
            await different.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(3, different.ExitCode, await differentError);
            StringAssert.Contains(await differentError, "another service already serves");
            same = Start(firstData); var sameError = same.StandardError.ReadToEndAsync();
            await same.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Assert.AreEqual(3, same.ExitCode, await sameError);
            Assert.IsFalse(owner.HasExited);
            owner.Kill(true); await owner.WaitForExitAsync();
            next = Start(firstData); var nextError = next.StandardError.ReadToEndAsync();
            await Ready(next);
            Assert.IsFalse(next.HasExited);
            next.Kill(true); await next.WaitForExitAsync(); await nextError;
        }
        finally
        {
            foreach (var p in new[] { same, different, next })
                if (p is not null) { if (!p.HasExited) { p.Kill(true); await p.WaitForExitAsync(); } p.Dispose(); }
            if (!owner.HasExited) { owner.Kill(true); await owner.WaitForExitAsync(); }
            await ownerError;
        }
    }
}
