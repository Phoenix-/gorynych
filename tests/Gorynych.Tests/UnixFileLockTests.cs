using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public class UnixFileLockTests
{
    [TestMethod]
    public void HostNamesAreValidated()
    {
        Assert.AreEqual("host-claude.lock", Path.GetFileName(UnixFileLock.LockPath("data", UnixFileLock.HostKey("claude", ""))));
        Assert.AreEqual("host-claude-abcdef.0123.lock", Path.GetFileName(UnixFileLock.LockPath("data", UnixFileLock.HostKey("claude", "abcdef.0123"))));
        Assert.IsTrue(UnixFileLock.ValidSlot(".0123"));
        Assert.ThrowsExactly<ArgumentException>(() => UnixFileLock.HostKey("../bad", ""));
        Assert.ThrowsExactly<ArgumentException>(() => UnixFileLock.HostKey("kimi", "../bad"));
        Assert.IsFalse(UnixFileLock.ValidSlot("aa..bb"));
    }

    [TestMethod]
    public async Task SocketProbeTimesOutAndFailsClosed()
    {
        var watch = Stopwatch.StartNew();
        var result = await UnixSocketProbe.CheckAsync("timeout-test", TimeSpan.FromMilliseconds(100),
            (_, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct));
        Assert.AreEqual(UnixSocketProbe.Result.TimedOut, result);
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(3));
    }

    [TestMethod]
    public void SocketInsideDataIsRefusedIncludingAliases()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = TestDirs.New(); var outside = TestDirs.New();
        Assert.IsTrue(UnixSocketProbe.InsideData(Path.Combine(data, "locks", "socket"), data));
        Assert.IsFalse(UnixSocketProbe.InsideData(Path.Combine(outside, "socket"), data));
        var alias = Path.Combine(outside, "data-link"); Directory.CreateSymbolicLink(alias, data);
        Assert.IsTrue(UnixSocketProbe.InsideData(Path.Combine(alias, "socket"), data));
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
    public void HeldHostFileSkipsLegacyMutexProbe()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = TestDirs.New(); var key = UnixFileLock.HostKey("kimi", "a1");
        using var holder = UnixFileLock.Acquire(data, key, TimeSpan.Zero);
        Assert.IsNotNull(holder);
        Assert.IsTrue(HostNames.IsHeldUnix("pipe", "kimi", "a1", data, () => throw new InvalidOperationException("must not probe")));
        holder.Dispose();
        var called = false;
        Assert.IsTrue(HostNames.IsHeldUnix("pipe", "kimi", "a1", data, () => { called = true; return true; }));
        Assert.IsTrue(called);
    }

    [TestMethod]
    public void MigrationHostProbePreservesUnknownResult()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = TestDirs.New();
        bool Broken() => throw new InvalidOperationException("legacy probe unavailable");
        Assert.IsFalse(HostNames.IsHeldUnix("pipe", "kimi", "a1", data, Broken));
        var error = Assert.ThrowsExactly<IOException>(() => HostNames.IsHeldUnix("pipe", "kimi", "a1", data, Broken, strict: true));
        Assert.IsInstanceOfType<InvalidOperationException>(error.InnerException);
        var logs = new List<string>();
        LegacyStorageFixture.Sessions(Path.Combine(data, "sessions.json"));
        Assert.ThrowsExactly<IOException>(() => SessionStorage.Open(data, ["kimi"],
            (a, s) => HostNames.IsHeldUnix("pipe", a, s, data, Broken, strict: true), _ => "current", logs.Add, previousClean: true));
        Assert.IsTrue(logs.Any(line => line.Contains("could not check host", StringComparison.Ordinal)));
        Assert.IsFalse(File.Exists(Path.Combine(data, "gorynych.db")));
    }

    [TestMethod]
    public void ExistingSocketIsDistinguishedFromFilesAndDirectories()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestDirs.New(); var regular = Path.Combine(root, "file"); File.WriteAllText(regular, "kept");
        Assert.IsTrue(UnixSocketProbe.RefusesNonSocket(regular, out _));
        Assert.IsFalse(UnixSocketProbe.RefusesNonSocket(Path.Combine(root, "missing"), out _));
        Assert.IsFalse(UnixSocketProbe.RefusesNonSocket(root, out _));
        var link = Path.Combine(root, "link"); File.CreateSymbolicLink(link, regular);
        Assert.IsTrue(UnixSocketProbe.RefusesNonSocket(link, out _));
        var dirLink = Path.Combine(root, "dir-link"); Directory.CreateSymbolicLink(dirLink, root);
        Assert.IsTrue(UnixSocketProbe.RefusesNonSocket(dirLink, out _));
        var dangling = Path.Combine(root, "dangling"); File.CreateSymbolicLink(dangling, Path.Combine(root, "absent"));
        Assert.IsTrue(UnixSocketProbe.RefusesNonSocket(dangling, out _));
        var socketPath = Path.Combine(Path.GetTempPath(), "gs-" + Guid.NewGuid().ToString("N")[..8]);
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        try
        {
            socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(socketPath)); socket.Listen(1);
            Assert.IsFalse(UnixSocketProbe.RefusesNonSocket(socketPath, out _));
        }
        finally { socket.Dispose(); File.Delete(socketPath); }
    }

    [TestMethod]
    public async Task ServiceWillNotReplaceAnotherFoldersHeldLockFile()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestDirs.New(); var other = Path.Combine(root, "other"); Directory.CreateDirectory(other);
        var protectedFile = Path.Combine(other, "service.lock"); File.WriteAllText(protectedFile, "keep this");
        using var holder = new FileStream(protectedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var data = TestDirs.New();
        var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", data, "--pipe", protectedFile, "--hosts", "off"])
        { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
        using var child = Process.Start(info)!; var error = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(2, child.ExitCode, await error);
            StringAssert.Contains(await error, "refusing to replace a non-socket file at");
            Assert.IsTrue(File.Exists(protectedFile));
            holder.Position = 0;
            using var reader = new StreamReader(holder, leaveOpen: true);
            Assert.AreEqual("keep this", await reader.ReadToEndAsync());
        }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
    }

    [TestMethod]
    public async Task ServiceRefusesFifoWithoutWaitingForAWriter()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestDirs.New(); var fifo = Path.Combine(root, "fifo");
        using var maker = Process.Start(new ProcessStartInfo("mkfifo", [fifo]) { UseShellExecute = false, RedirectStandardError = true })!;
        var makerError = maker.StandardError.ReadToEndAsync();
        await maker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(0, maker.ExitCode, await makerError);
        var data = TestDirs.New();
        var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", data, "--pipe", fifo, "--hosts", "off"])
        { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
        using var child = Process.Start(info)!; var error = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.AreEqual(2, child.ExitCode, await error);
            StringAssert.Contains(await error, "refusing to replace a non-socket file at");
            Assert.IsTrue(File.Exists(fifo));
        }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } File.Delete(fifo); }
    }

    [TestMethod]
    public void UnresolvableSocketLinkFailsPathValidation()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestDirs.New(); var pipe = Path.Combine(root, "loop"); File.CreateSymbolicLink(pipe, pipe);
        try
        {
            Assert.ThrowsExactly<IOException>(() => UnixSocketProbe.InsideData(pipe, TestDirs.New()));
            Assert.IsNotNull(new FileInfo(pipe).LinkTarget);
        }
        finally { File.Delete(pipe); }
    }

    [TestMethod]
    public async Task ServiceWillNotReplaceARegularHostSocketPath()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestDirs.New(); var pipe = Path.Combine(root, "pipe"); var hostFile = pipe + ".hosts";
        File.WriteAllText(hostFile, "keep host");
        var data = TestDirs.New();
        var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", data, "--pipe", pipe, "--hosts", "on"])
        { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
        using var child = Process.Start(info)!; var error = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(2, child.ExitCode, await error);
            StringAssert.Contains(await error, "refusing to replace a non-socket file at");
            Assert.AreEqual("keep host", File.ReadAllText(hostFile));
        }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
    }

    [TestMethod]
    public async Task HostRetriesWhenProbeBrieflyHoldsLock()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = TestDirs.New(); var pipe = "host-probe-" + Guid.NewGuid().ToString("N");
        var key = UnixFileLock.HostKey("kimi", "a1");
        using var probe = UnixFileLock.Acquire(data, key, TimeSpan.Zero);
        Assert.IsNotNull(probe);
        Assert.IsTrue(HostNames.IsHeld(pipe, "kimi", "a1", data));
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
    public async Task CoreClrLegacyHostMutexIsDetected()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = TestDirs.New(); var runtime = Path.Combine(root, "runtime"); Directory.CreateDirectory(runtime);
        var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
        var pipe = "legacy-" + Guid.NewGuid().ToString("N");
        Process Start(params string[] args)
        {
            var info = new ProcessStartInfo(ReportHostProbe.Executable(), args)
            { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.Environment["XDG_RUNTIME_DIR"] = runtime;
            return Process.Start(info)!;
        }
        using var holder = Start("legacy-mutex-hold", pipe, "kimi", "a1");
        try
        {
            Assert.AreEqual("ready", await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            using var checker = Start("legacy-mutex-check", pipe, "kimi", "a1", data);
            var output = checker.StandardOutput.ReadToEndAsync(); var error = checker.StandardError.ReadToEndAsync();
            await checker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(0, checker.ExitCode, await error);
            Assert.AreEqual("held", (await output).Trim());
        }
        finally { if (!holder.HasExited) { holder.Kill(true); await holder.WaitForExitAsync(); } }
    }

    [TestMethod]
    public async Task SameDataIsLockedAcrossTempDirectoryAliases()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = TestDirs.New(); var data = Path.Combine(root, "data");
        var temp = Path.Combine(root, "temp"); Directory.CreateDirectory(temp);
        var alias = Path.Combine(root, "alias"); Directory.CreateSymbolicLink(alias, temp);
        var pipe = "ta-" + Guid.NewGuid().ToString("N")[..8];
        Process Start(string tmp)
        {
            var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", data, "--pipe", pipe, "--hosts", "off"])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            info.Environment["TMPDIR"] = tmp;
            info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
            return Process.Start(info)!;
        }
        using var owner = Start(temp); Process? other = null;
        var ownerError = owner.StandardError.ReadToEndAsync();
        try
        {
            var socket = Path.Combine(temp, "CoreFxPipe_" + pipe); var until = DateTime.UtcNow.AddSeconds(20);
            var ready = false;
            while (DateTime.UtcNow < until && !owner.HasExited)
            {
                if (await UnixSocketProbe.CheckAsync(socket, TimeSpan.FromMilliseconds(200)) == UnixSocketProbe.Result.Occupied) { ready = true; break; }
                await Task.Delay(50);
            }
            Assert.IsTrue(ready, "owner did not open its isolated socket");
            other = Start(alias); var error = other.StandardError.ReadToEndAsync();
            await other.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Assert.AreEqual(3, other.ExitCode, await error);
            Assert.IsFalse(owner.HasExited);
        }
        finally
        {
            if (other is not null) { if (!other.HasExited) { other.Kill(true); await other.WaitForExitAsync(); } other.Dispose(); }
            if (!owner.HasExited) { owner.Kill(true); await owner.WaitForExitAsync(); }
            await ownerError;
        }
    }

    [TestMethod]
    public async Task ServiceRefusesAnOccupiedHostSocket()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = TestDirs.New(); var pipe = "oh-" + Guid.NewGuid().ToString("N")[..8];
        var hostPath = UnixFileLock.SocketPath(HostNames.Pipe(pipe));
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(hostPath)); listener.Listen(1);
        var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", data, "--pipe", pipe, "--hosts", "on"])
        { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
        using var child = Process.Start(info)!; var error = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(3, child.ExitCode, await error);
            StringAssert.Contains(await error, "socket is occupied");
        }
        finally
        {
            if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); }
            listener.Dispose(); File.Delete(hostPath);
        }
    }

    [TestMethod]
    public async Task ServiceRejectsSocketInsideData()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = Path.Combine(TestDirs.New(), "data"); var pipe = Path.Combine(data, "locks", "socket");
        var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", data, "--pipe", pipe, "--hosts", "off"])
        { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
        using var child = Process.Start(info)!; var error = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(2, child.ExitCode, await error);
            StringAssert.Contains(await error, "outside the data folder");
            Assert.IsFalse(Directory.Exists(data));
        }
        finally { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } }
    }

    [TestMethod]
    public async Task ServicesExcludeOthersAndReleaseOnExit()
    {
        if (OperatingSystem.IsWindows()) return;
        var firstData = TestDirs.New(); var secondData = TestDirs.New();
        var pipe = "file-lock-" + Guid.NewGuid().ToString("N");
        Process Start(string data, string? name = null)
        {
            var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", data, "--pipe", name ?? pipe, "--hosts", "off"])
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
            same = Start(firstData, pipe + "-other"); var sameError = same.StandardError.ReadToEndAsync();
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
