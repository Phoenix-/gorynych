using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class DoctorCommandTests
{
    [TestMethod]
    public async Task MissingOptionalHarnessesAreSkipped()
    {
        var checks = await DoctorCommand.CheckAsync(_ => null, (_, _, _) => Task.FromResult<string?>(null));
        foreach (var name in new[] { "kimi", "dsh", "omp" })
            Assert.AreEqual($"skip {name}: not installed (optional)", DoctorCommand.FormatLine(checks.Single(c => c.Name == name)));
        foreach (var name in new[] { "claude", "codex", "node", "npm", "claude-agent-acp", "codex-acp" })
            Assert.AreEqual("missing", checks.Single(c => c.Name == name).Status);
    }

    [TestMethod]
    public async Task ReportsMissingUnknownOutdatedAndCheckedVersions()
    {
        string? Find(string name) => name == "npm" ? null : "fake/" + name;
        Task<string?> Probe(string name, string _, CancellationToken ct) => Task.FromResult<string?>(name switch
        {
            "claude" => "2.1.327 (Claude Code)", "codex" => "codex-cli 0.173.0", "node" => "v22.1.0",
            "claude-agent-acp" => "0.115.0", "codex-acp" => "@agentclientprotocol/codex-acp 2.13.0",
            "kimi" => "2.8.1", "dsh" => "0.2.2-rc.5", "omp" => null, _ => null
        });
        var checks = await DoctorCommand.CheckAsync(Find, Probe);
        Assert.AreEqual(9, checks.Count);
        Assert.AreEqual("warn", checks.Single(c => c.Name == "claude").Status);
        StringAssert.Contains(checks.Single(c => c.Name == "claude").Hint!, "2.1.328");
        Assert.AreEqual("missing", checks.Single(c => c.Name == "npm").Status);
        Assert.AreEqual("warn", checks.Single(c => c.Name == "omp").Status);
        Assert.AreEqual("ok", checks.Single(c => c.Name == "dsh").Status);
        Assert.AreEqual("ok", checks.Single(c => c.Name == "codex-acp").Status);
        Assert.IsTrue(checks.Where(c => c.Status != "ok").All(c => !string.IsNullOrEmpty(c.Hint)));
        var json = DoctorCommand.ToJson(checks);
        Assert.AreEqual(9, json["checks"]!.AsArray().Count);
        Assert.AreEqual("missing", (string?)json["checks"]!.AsArray().Single(c => (string?)c?["name"] == "npm")?["status"]);
    }

    [TestMethod]
    public void DoctorAcceptsOnlyJsonOption()
    {
        Assert.AreEqual("doctor", CommandLine.Parse(["doctor", "--json", "--verbose"]).Command);
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["doctor", "--data", "x"]));
    }

    [TestMethod]
    public void NpmVersionReadsOnlyPackageJson()
    {
        var root = TestDirs.New(); var shim = Path.Combine(root, "npm.cmd");
        var manifest = Path.Combine(root, "node_modules", "npm", "package.json");
        var reads = new List<string>();
        var version = DoctorCommand.NpmVersion(shim, p => p == manifest, p => { reads.Add(p); return "{\"name\":\"npm\",\"version\":\"10.1.2\"}"; });
        Assert.AreEqual("10.1.2", version); CollectionAssert.AreEqual(new[] { manifest }, reads);
        Assert.IsNull(DoctorCommand.NpmVersion(shim, _ => false, _ => throw new AssertFailedException("unexpected read")));
        var unixShim = Path.Combine(root, "bin", "npm");
        var unixManifest = Path.Combine(root, "lib", "node_modules", "npm", "package.json");
        Assert.AreEqual("11.0.0", DoctorCommand.NpmVersion(unixShim, p => p == unixManifest, _ => "{\"name\":\"npm\",\"version\":\"11.0.0\"}"));
    }

    [TestMethod]
    public void WindowsScriptProbeUsesCommandInterpreter()
    {
        var info = DoctorCommand.VersionStartInfo(@"C:\tools\omp.cmd", true, "cmd.exe");
        Assert.AreEqual("cmd.exe", info.FileName); StringAssert.Contains(info.Arguments, "/d /s /c");
        StringAssert.Contains(info.Arguments, "omp.cmd"); StringAssert.Contains(info.Arguments, "--version");
        var direct = DoctorCommand.VersionStartInfo("omp", false, null);
        Assert.AreEqual("omp", direct.FileName); Assert.AreEqual("--version", direct.ArgumentList.Single());
    }

    [TestMethod]
    public async Task NpmShimIsNeverStarted()
    {
        var root = TestDirs.New(); var marker = Path.Combine(root, "ran");
        var shim = Path.Combine(root, OperatingSystem.IsWindows() ? "npm.cmd" : "npm");
        File.WriteAllText(shim, OperatingSystem.IsWindows() ? $"@echo ran > \"{marker}\"\r\n" : $"#!/bin/sh\necho ran > '{marker}'\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var package = Path.Combine(root, "node_modules", "npm"); Directory.CreateDirectory(package);
        var manifest = Path.Combine(package, "package.json"); File.WriteAllText(manifest, "{\"name\":\"npm\",\"version\":\"10.0.0\"}");
        Assert.AreEqual("10.0.0", await DoctorCommand.ProbeAsync("npm", shim, CancellationToken.None));
        File.Delete(manifest);
        Assert.IsNull(await DoctorCommand.ProbeAsync("npm", shim, CancellationToken.None));
        Assert.IsFalse(File.Exists(marker), "npm must never execute");
    }

    [TestMethod]
    public async Task OmpCmdVersionProbeUsesTheShimOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var shim = Path.Combine(TestDirs.New(), "omp.cmd");
        File.WriteAllText(shim, "@echo omp/19.4.9\r\n");
        Assert.AreEqual("omp/19.4.9", await DoctorCommand.ProbeAsync("omp", shim, CancellationToken.None));
    }
}
