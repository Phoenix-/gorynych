using System.Text;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public async Task NativeProcessDiskAuditRequiresEmptyUnixHostLock()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Unix exclusive file lock.");
        const string agent = "claude-acp";
        await using var lab = new ProcessLab(agent, TestDirs.New(), "root");
        using var held = UnixFileLock.Acquire(lab.Data, UnixFileLock.HostKey(agent, "0123456789ab"), TimeSpan.Zero);
        Assert.IsNotNull(held);
        lab.CheckDisk("sentinel");
        held.Write("unexpected"u8);
        held.Flush();
        Assert.ThrowsExactly<AssertFailedException>(() => lab.CheckDisk("sentinel"));
    }

    [TestMethod]
    public async Task NativeProcessDiskAuditIncludesTheClosingHostLog()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows sharing violation.");
        var file = Path.Combine(TestDirs.New(), "host-closing.log");
        using var started = new ManualResetEventSlim();
        Task<byte[]> read;
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            stream.Write("first line\n"u8);
            stream.Flush();
            Assert.ThrowsExactly<IOException>(() => File.ReadAllBytes(file));
            read = Task.Run(() =>
            {
                started.Set();
                return ProcessLab.ReadAfterShutdown(file);
            });
            Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(10)));
            await Task.Delay(80);
            stream.Write("last line\n"u8);
        }
        Assert.AreEqual("first line\nlast line\n", Encoding.UTF8.GetString(await read));
        Assert.ThrowsExactly<FileNotFoundException>(() => ProcessLab.ReadAfterShutdown(file + ".missing"));
    }
}
