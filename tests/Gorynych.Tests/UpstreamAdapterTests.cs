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
        File.WriteAllText(Path.Combine(package, "package.json"), "version 1");
        var entry = Path.Combine(package, "dist", "index.js");
        File.WriteAllText(entry, "first");
        var adapter = new UpstreamAdapter(name, shim, root);
        var old = adapter.Identity();
        Assert.AreEqual(old, adapter.Identity());
        File.WriteAllText(entry, "second");
        Assert.AreNotEqual(old, adapter.Identity());
    }
}
