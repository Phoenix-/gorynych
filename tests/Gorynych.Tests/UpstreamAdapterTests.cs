using Gorynych.Adapters.Upstream;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamAdapterTests
{
    [TestMethod]
    [DoNotParallelize]
    [DataRow("claude-acp", "claude", "CLAUDE_CODE_EXECUTABLE")]
    [DataRow("codex-acp", "codex", "CODEX_PATH")]
    public async Task CmdShimRelaysStdioAndGetsInstalledNativePath(string name, string native, string variable)
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows cmd shim test");
        var root = TestDirs.New();
        var shim = Path.Combine(root, "upstream.cmd");
        var nativePath = Path.Combine(root, native + ".cmd");
        File.WriteAllText(nativePath, "@exit /b 0\r\n");
        File.WriteAllText(shim, "@echo off\r\nif \"%1\"==\"--version\" (echo 0.115.0 & exit /b 0)\r\nset /p request=\r\necho {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}\r\necho %" + variable + "%\r\n");
        var previous = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", root + Path.PathSeparator + previous);
            await using var agent = await new UpstreamAdapter(name, shim, root).StartAsync(CancellationToken.None);
            using var writer = new StreamWriter(agent.Output) { AutoFlush = true };
            using var reader = new StreamReader(agent.Input);
            await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}");
            Assert.AreEqual("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}", await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.IsTrue(string.Equals(nativePath, await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)), StringComparison.OrdinalIgnoreCase));
        }
        finally { Environment.SetEnvironmentVariable("PATH", previous); }
    }

    [TestMethod]
    [DataRow("claude-acp", "claude-agent-acp")]
    [DataRow("codex-acp", "codex-acp")]
    public void IdentityChangesWhenNpmPackageChanges(string name, string packageName)
    {
        var root = TestDirs.New();
        var bin = Path.Combine(root, ".bin");
        var package = Path.Combine(root, "@agentclientprotocol", packageName);
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(Path.Combine(package, "dist"));
        var shim = Path.Combine(bin, packageName + ".cmd");
        File.WriteAllText(shim, "shim");
        File.WriteAllText(Path.Combine(package, "package.json"), "{\"name\":\"@agentclientprotocol/" + packageName + "\",\"version\":\"1\"}");
        var entry = Path.Combine(package, "dist", "index.js");
        File.WriteAllText(entry, "first");
        var adapter = new UpstreamAdapter(name, shim, root);
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        var old = adapter.GenerationIdentity;
        Assert.IsNotNull(old);
        File.WriteAllText(entry, "second version");
        adapter.RefreshGenerationIdentity();
        Assert.AreEqual(old, adapter.GenerationIdentity, "one observation is not enough");
        adapter.RefreshGenerationIdentity();
        Assert.AreNotEqual(old, adapter.GenerationIdentity);
    }

    [TestMethod]
    public void GlobalWindowsPackageChangesIdentityAndErrorsPreserveIt()
    {
        var root = TestDirs.New();
        var shim = Path.Combine(root, "codex-acp.cmd");
        var package = Path.Combine(root, "node_modules", "@agentclientprotocol", "codex-acp");
        Directory.CreateDirectory(Path.Combine(package, "dist"));
        File.WriteAllText(shim, "shim");
        var metadata = Path.Combine(package, "package.json");
        File.WriteAllText(metadata, "{\"name\":\"@agentclientprotocol/codex-acp\",\"version\":\"1\"}");
        File.WriteAllText(Path.Combine(package, "dist", "index.js"), "entry");
        var adapter = new UpstreamAdapter("codex-acp", shim, root);
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        var first = adapter.GenerationIdentity;
        File.WriteAllText(metadata, "{\"name\":\"@agentclientprotocol/codex-acp\",\"version\":\"22\"}");
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        Assert.AreNotEqual(first, adapter.GenerationIdentity);
        var stable = adapter.GenerationIdentity;
        File.WriteAllText(metadata, "{");
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        Assert.AreEqual(stable, adapter.GenerationIdentity);
        var fresh = new UpstreamAdapter("codex-acp", shim, root);
        fresh.RefreshGenerationIdentity(); fresh.RefreshGenerationIdentity();
        Assert.IsNull(fresh.GenerationIdentity);
    }

    [TestMethod]
    public void StandaloneDoesNotDependOnUnrelatedPackage()
    {
        var root = TestDirs.New();
        var exe = Path.Combine(root, "standalone.exe");
        File.WriteAllText(exe, "executable");
        File.WriteAllText(Path.Combine(root, "package.json"), "{\"name\":\"other\"}");
        var adapter = new UpstreamAdapter("codex-acp", exe, root);
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        var first = adapter.GenerationIdentity;
        File.WriteAllText(Path.Combine(root, "package.json"), "{\"name\":\"changed\"}");
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        Assert.AreEqual(first, adapter.GenerationIdentity);
    }

    [TestMethod]
    public void UnixGlobalLinkTracksItsPackage()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Unix symbolic link layout");
        var root = TestDirs.New();
        var bin = Path.Combine(root, "bin");
        var package = Path.Combine(root, "lib", "node_modules", "@agentclientprotocol", "codex-acp");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(Path.Combine(package, "dist"));
        var entry = Path.Combine(package, "dist", "index.js");
        File.WriteAllText(entry, "entry");
        var metadata = Path.Combine(package, "package.json");
        File.WriteAllText(metadata, "{\"name\":\"@agentclientprotocol/codex-acp\",\"version\":\"1\"}");
        var shim = Path.Combine(bin, "codex-acp");
        File.CreateSymbolicLink(shim, entry);
        var adapter = new UpstreamAdapter("codex-acp", shim, root);
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        var old = adapter.GenerationIdentity;
        File.WriteAllText(metadata, "{\"name\":\"@agentclientprotocol/codex-acp\",\"version\":\"22\"}");
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        Assert.AreNotEqual(old, adapter.GenerationIdentity);
    }
}
