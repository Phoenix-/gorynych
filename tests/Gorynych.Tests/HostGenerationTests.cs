using System.Diagnostics;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

[TestClass]
public sealed class HostGenerationTests
{
    [TestMethod]
    public void UpstreamV2ChangesOnlyTheSelectedAdaptersHostGeneration()
    {
        const string claude = "claude-acp";
        const string codex = "codex-acp";
        var off = CommandLine.Parse([]);
        var onlyCodex = CommandLine.Parse(["--upstream-acp-v2", codex]);
        var onlyClaude = CommandLine.Parse(["--upstream-acp-v2", claude]);
        var both = CommandLine.Parse(["--upstream-acp-v2", "codex-acp,claude-acp"]);
        var legacy = CommandLine.Parse(["--upstream-acp-v2"]);
        static HostGeneration Generation(CommandLine line, string adapter) =>
            new("same build", [.. line.AdapterArguments(adapter), "upstream:same executable"]);

        CollectionAssert.AreEqual(Array.Empty<string>(), off.AdapterArguments(claude));
        CollectionAssert.AreEqual(Array.Empty<string>(), off.AdapterArguments(codex));
        Assert.IsTrue(Generation(off, claude).Same(Generation(onlyCodex, claude)));
        Assert.IsFalse(Generation(off, codex).Same(Generation(onlyCodex, codex)));
        Assert.IsTrue(Generation(onlyClaude, claude).Same(Generation(both, claude)));
        Assert.IsFalse(Generation(onlyClaude, codex).Same(Generation(both, codex)));
        Assert.IsTrue(Generation(onlyCodex, codex).Same(Generation(both, codex)));
        Assert.IsFalse(Generation(onlyCodex, claude).Same(Generation(both, claude)));

        CollectionAssert.AreEqual(new[] { "--peer-turn-replies", "--upstream-acp-v2" }, legacy.AdapterArguments(claude));
        CollectionAssert.AreEqual(new[] { "--upstream-acp-v2" }, legacy.AdapterArguments(codex));
        foreach (var adapter in new[] { claude, codex })
        {
            Assert.IsTrue(Generation(legacy, adapter).Same(Generation(both, adapter)));
            foreach (var service in new[] { off, onlyCodex, onlyClaude, both })
            {
                var host = CommandLine.Parse(["host", "--adapter", adapter, .. service.AdapterArguments(adapter)]);
                Assert.AreEqual(service.UpstreamAcpV2For(adapter), host.UpstreamAcpV2For(adapter));
                Assert.IsTrue(Generation(host, adapter).Same(Generation(service, adapter)));
            }
        }
    }

    [TestMethod]
    [DataRow("Gorynych.Service.exe", "Gorynych.Service.dll")]
    [DataRow("Gorynych.Service", "Gorynych.Service.dll")]
    public void OnDisk_UnversionedApphost_ReadsTheMatchingAssembly(string entry, string managed)
    {
        var dir = TestDirs.New();
        var exe = Path.Combine(dir, entry);
        File.WriteAllText(exe, "an apphost without a version resource");
        var assembly = typeof(HostGeneration).Assembly.Location;
        File.Copy(assembly, Path.Combine(dir, managed));

        var disk = HostGeneration.OnDisk(exe);
        var version = FileVersionInfo.GetVersionInfo(assembly).ProductVersion;
        Assert.IsFalse(string.IsNullOrWhiteSpace(version));
        Assert.AreEqual(version, disk.Version);
        Assert.IsNotNull(disk.Build);
        StringAssert.StartsWith(disk.Build, version.Split('+')[0] + "+");
        Assert.IsNull(disk.Unread);
    }

    [TestMethod]
    public void OnDisk_UnversionedApphost_DoesNotBorrowAnUnrelatedAssemblyVersion()
    {
        var dir = TestDirs.New();
        var exe = Path.Combine(dir, TestDirs.Exe("Gorynych.Other"));
        File.WriteAllText(exe, "an apphost without a version resource");
        File.Copy(typeof(HostGeneration).Assembly.Location, Path.Combine(dir, "Gorynych.Service.dll"));

        var disk = HostGeneration.OnDisk(exe);
        Assert.IsNull(disk.Version);
        Assert.IsNotNull(disk.Build);
        StringAssert.StartsWith(disk.Build, "unknown+");
        Assert.IsNull(disk.Unread);
    }
}
