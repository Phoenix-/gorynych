using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    public void NativeCatalogUpdateCarriesOnlyNativeSlotNames()
    {
        var data = TestDirs.New();
        var report = JsonNode.Parse("""
            { "agents": [
                { "name": "codex-acp", "hosts": [
                    { "slot": "abcdef012345", "sessions": ["secret"], "options": ["secret"] },
                    { "slot": "aa0123456789" }] },
                { "name": "claude-acp", "hosts": [{ "slot": "123456789abc" }] },
                { "name": "claude", "hosts": [{ "slot": "123456789abc.11223344" }] }
            ] }
            """)!.AsObject();
        report["dataDirectory"] = data;
        UpdateCommand.RememberNativeHosts(report, data);
        Assert.IsFalse(Directory.Exists(Path.Combine(data, "locks")));
        report["_meta"] = new JsonObject { ["gorynych/nativeSessions"] = new JsonObject() };
        Assert.ThrowsExactly<PackageException>(() => UpdateCommand.RememberNativeHosts(report, TestDirs.New()));
        UpdateCommand.RememberNativeHosts(report, data);
        UpdateCommand.RememberNativeHosts(report, data);
        CollectionAssert.AreEquivalent(new[] { "abcdef012345", "aa0123456789" }, HostNames.NativeSlots(data, "codex-acp").ToArray());
        Assert.AreEqual("123456789abc", HostNames.NativeSlots(data, "claude-acp").Single());
        var files = Directory.GetFiles(Path.Combine(data, "locks"));
        Assert.AreEqual(3, files.Length);
        Assert.IsTrue(files.All(path => new FileInfo(path).Length == 0));
        Assert.ThrowsExactly<IOException>(() => HostNames.RememberNativeSlot(data, "codex-acp", "../bad/entry"));
    }

    // At startup the native catalog has no HostSlot. This simulates the old
    // process waiting to reconnect while an editor resumes into the new build.
    [TestMethod]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeCatalogWaitsForPriorGeneration(string name)
    {
        var data = TestDirs.New();
        var pipe = "gyn207-" + Guid.NewGuid().ToString("N");
        var old = new HostGeneration("old", []).Key;
        var key = UnixFileLock.HostKey(name, old);
        var path = UnixFileLock.LockPath(data, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        using var held = OperatingSystem.IsWindows()
            ? (IDisposable)new Mutex(false, HostNames.Mutex(pipe, name, old), HostNames.MutexOptions)
            : UnixFileLock.Acquire(data, key, TimeSpan.Zero)!;
        var launcher = new ProcessHostLauncher("unused", pipe, data, _ => []);
        Assert.IsTrue(launcher.IsAlive(name, old));
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = data, ServiceId = "test", AcpV2 = true, Hosts = launcher,
            HostToken = InProcessHosts.Token, HostGeneration = _ => new HostGeneration("current", []),
            NativeRuntime = true, NativeSelection = NativeDiscovery.Catalog(name),
            FollowNativeHistory = true, ReplayNativeWork = true,
        }, [new TurnAgent(name)]);
        var record = new SessionRecord { SessionId = Session, Agent = name };
        using var stop = new CancellationTokenSource();
        var wait = service.Agent(name).AwaitHostOfAsync(record, stop.Token);
        Assert.IsFalse(wait.IsCompleted, "A new host must not resume a root before the old host reports.");
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
        held.Dispose();
        Assert.IsFalse(launcher.IsAlive(name, old));
        Assert.IsTrue(File.Exists(path));
        await service.Agent(name).AwaitHostOfAsync(record, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
    }
}
