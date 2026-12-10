using System.Diagnostics;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public class MutexEnvironmentTests
{
    [TestMethod]
    public void RuntimeDirectoryPredicateFollowsLinksAndChecksAccess()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TestDirs.New();
        var valid = Path.Combine(root, "valid");
        Directory.CreateDirectory(valid);
        Assert.IsTrue(MutexEnvironment.Usable(valid));
        Assert.IsFalse(MutexEnvironment.Usable(Path.Combine(root, "missing")));
        var file = Path.Combine(root, "file"); File.WriteAllText(file, "");
        Assert.IsFalse(MutexEnvironment.Usable(file));
        var link = Path.Combine(root, "link"); Directory.CreateSymbolicLink(link, valid);
        Assert.IsTrue(MutexEnvironment.Usable(link));
        File.SetUnixFileMode(valid, UnixFileMode.None);
        try { Assert.IsFalse(MutexEnvironment.Usable(valid)); }
        finally { File.SetUnixFileMode(valid, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [TestMethod]
    public void MutexFailureExplainsCauseAndRemedy()
    {
        var message = MutexEnvironment.Describe(new IOException("test path failure"));
        StringAssert.Contains(message, "named mutex unavailable");
        StringAssert.Contains(message, "test path failure");
        if (!OperatingSystem.IsWindows())
        {
            StringAssert.Contains(message, "XDG_RUNTIME_DIR");
            StringAssert.Contains(message, "user entry");
        }
    }

    [TestMethod]
    public async Task BrokenRuntimeDirectoryStillExcludesSecondService()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = TestDirs.New();
        var pipe = "mutex-env-" + Guid.NewGuid().ToString("N");
        Process Start()
        {
            var info = new ProcessStartInfo(BridgeTests.ServiceExe(), ["serve", "--data", dir, "--pipe", pipe, "--hosts", "off"])
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            info.Environment["XDG_RUNTIME_DIR"] = Path.Combine(dir, "missing-runtime-dir");
            info.Environment["GORYNYCH_TEST_REQUIRE_ISOLATION"] = "1";
            return Process.Start(info)!;
        }
        using var owner = Start();
        Process? other = null;
        var ownerError = owner.StandardError.ReadToEndAsync();
        try
        {
            var connected = false;
            var until = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < until && !owner.HasExited)
            {
                await using var connection = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromMilliseconds(300));
                if (connection is not null) { connected = true; break; }
                await Task.Delay(50);
            }
            Assert.IsTrue(connected, "service did not open its isolated pipe");
            other = Start();
            var otherError = other.StandardError.ReadToEndAsync();
            await other.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Assert.AreEqual(3, other.ExitCode, await otherError);
            Assert.IsFalse(owner.HasExited);
        }
        finally
        {
            if (other is not null) { if (!other.HasExited) { other.Kill(true); await other.WaitForExitAsync(); } other.Dispose(); }
            if (!owner.HasExited) { owner.Kill(true); await owner.WaitForExitAsync(); }
            await ownerError;
        }
    }
}
