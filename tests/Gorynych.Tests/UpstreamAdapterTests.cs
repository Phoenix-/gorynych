using Gorynych.Adapters.Upstream;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using System.Text.Json.Nodes;

namespace Gorynych.Tests;

[TestClass]
public sealed class UpstreamAdapterTests
{
    [TestMethod]
    [DoNotParallelize]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task FakeUpstream_LifecycleThroughConductor()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows npm shim fixture");
        var root = TestDirs.New();
        var native = Path.Combine(root, "codex.cmd");
        var shim = Path.Combine(root, "upstream.cmd");
        var script = Path.Combine(root, "fake.js");
        var closed = Path.Combine(root, "closed.txt");
        File.WriteAllText(native, "@exit /b 0\r\n");
        File.WriteAllText(shim, "@echo off\r\nnode \"" + script + "\" %*\r\n");
        File.WriteAllText(script, """
            const fs = require('fs');
            if (process.argv.includes('--version')) { console.log('2.13.0'); process.exit(0); }
            const send = x => process.stdout.write(JSON.stringify(x) + '\n');
            let pending = null;
            require('readline').createInterface({ input: process.stdin }).on('line', line => {
              const m = JSON.parse(line), p = m.params || {};
              const reply = result => send({ jsonrpc:'2.0', id:m.id, result });
              const update = update => send({jsonrpc:'2.0', method:'session/update', params:{sessionId:p.sessionId, update}});
              switch (m.method) {
              case 'initialize': reply({protocolVersion:1, agentCapabilities:{sessionCapabilities:{close:{}, resume:{}}}}); break;
              case 'session/new': reply({sessionId:'fake-session'}); break;
              case 'session/prompt':
                pending = m.id;
                update({sessionUpdate:'agent_message_chunk',content:{type:'text',text:'hello '}});
                update({sessionUpdate:'agent_message_chunk',content:{type:'text',text:'world'}});
                update({sessionUpdate:'tool_call',toolCallId:'tool-1',title:'Example tool',kind:'other',status:'completed'});
                break;
              case 'session/cancel': if (pending !== null) { send({jsonrpc:'2.0',id:pending,result:{stopReason:'cancelled'}}); pending = null; } break;
              case 'session/close': fs.writeFileSync(process.env.FAKE_CLOSED, 'closed'); reply({}); break;
              default: if (m.id !== undefined) send({jsonrpc:'2.0',id:m.id,error:{code:-32601,message:m.method}});
              }
            });
            """);
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        var previousMarker = Environment.GetEnvironmentVariable("FAKE_CLOSED");
        try
        {
            Environment.SetEnvironmentVariable("PATH", root + Path.PathSeparator + previousPath);
            Environment.SetEnvironmentVariable("FAKE_CLOSED", closed);
            var adapter = new UpstreamAdapter("codex-acp", shim, root);
            await using var conductor = TestDirs.UnloadingAtOnce(root, adapter);
            await using var client = await TestClient.ConnectAsync(conductor, agent: "codex-acp");
            var session = (string)(await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
                new JsonObject { ["cwd"] = root, ["mcpServers"] = new JsonArray() }).WaitAsync(TimeSpan.FromSeconds(20)))!["sessionId"]!;
            var prompt = client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, new JsonObject
            {
                ["sessionId"] = session, ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "work" }),
            });
            await LinkHarness.Until(() => client.Snapshot().Any(u => (string?)u["toolCallId"] == "tool-1"), "fake tool call");
            var updates = client.Snapshot();
            Assert.AreEqual("hello world", string.Concat(updates.Where(u => (string?)u["sessionUpdate"] == "agent_message_chunk").Select(u => (string?)u["content"]?["text"])));
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = session });
            Assert.AreEqual("cancelled", (string?)(await prompt.WaitAsync(TimeSpan.FromSeconds(20)))!["stopReason"]);
            await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionClose, new JsonObject { ["sessionId"] = session }).WaitAsync(TimeSpan.FromSeconds(20));
            await LinkHarness.Until(() => File.Exists(closed), "session/close reached fake upstream");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            Environment.SetEnvironmentVariable("FAKE_CLOSED", previousMarker);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CmdGrandchildDiesOnDisposeOrEarlyWrapperExit(bool earlyExit)
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows job containment test");
        var root = TestDirs.New();
        var native = Path.Combine(root, "codex.cmd");
        var shim = Path.Combine(root, "upstream.cmd");
        var pidFile = Path.Combine(root, "child.pid");
        File.WriteAllText(native, "@exit /b 0\r\n");
        var script = "$p=Start-Process -FilePath 'powershell.exe' -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 300' -WindowStyle Hidden -PassThru; [IO.File]::WriteAllText('" + pidFile.Replace("'", "''") + "',[string]$p.Id)";
        File.WriteAllText(shim, "@echo off\r\nif \"%1\"==\"--version\" (echo 2.13.0 & exit /b 0)\r\npowershell.exe -NoProfile -Command \"" + script + "\"\r\n" + (earlyExit ? "exit /b 0\r\n" : "set /p value=\r\n"));
        var previous = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", root + Path.PathSeparator + previous);
            var agent = await new UpstreamAdapter("codex-acp", shim, root).StartAsync(CancellationToken.None);
            var disposed = false;
            try
            {
            var until = DateTime.UtcNow.AddSeconds(15);
            while (!File.Exists(pidFile) && DateTime.UtcNow < until) await Task.Delay(50);
            Assert.IsTrue(File.Exists(pidFile), "grandchild did not start");
            var pid = int.Parse(await File.ReadAllTextAsync(pidFile));
            if (!earlyExit)
            {
                using var running = System.Diagnostics.Process.GetProcessById(pid);
                Assert.IsFalse(running.HasExited, "grandchild must be running before disposal");
            }
            if (earlyExit) await agent.Exited.WaitAsync(TimeSpan.FromSeconds(10));
            else { await agent.DisposeAsync(); disposed = true; }
            until = DateTime.UtcNow.AddSeconds(15);
            bool alive()
            {
                try { using var child = System.Diagnostics.Process.GetProcessById(pid); return !child.HasExited; }
                catch (ArgumentException) { return false; }
            }
            while (alive() && DateTime.UtcNow < until) await Task.Delay(50);
            Assert.IsFalse(alive(), "grandchild survived its adapter");
            }
            finally { if (!disposed) await agent.DisposeAsync(); }
        }
        finally { Environment.SetEnvironmentVariable("PATH", previous); }
    }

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

    [TestMethod]
    public void NpmLinkOutsideNodeModulesTracksOnlyMatchingPackage()
    {
        var root = TestDirs.New();
        var bin = Path.Combine(root, "global", "bin");
        var package = Path.Combine(root, "work", "linked-checkout");
        var dist = Path.Combine(package, "dist");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(dist);
        var entry = Path.Combine(dist, "index.js");
        var metadata = Path.Combine(package, "package.json");
        var unrelated = Path.Combine(dist, "package.json");
        File.WriteAllText(entry, "entry");
        File.WriteAllText(metadata, "{\"name\":\"@agentclientprotocol/codex-acp\",\"version\":\"1\"}");
        File.WriteAllText(unrelated, "{\"name\":\"other\",\"version\":\"1\"}");
        var shim = Path.Combine(bin, "codex-acp");
        try { File.CreateSymbolicLink(shim, entry); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        { Assert.Inconclusive("Creating a symbolic link is unavailable: " + e.Message); }
        var adapter = new UpstreamAdapter("codex-acp", shim, root);
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        var first = adapter.GenerationIdentity;
        Assert.IsNotNull(first);
        File.WriteAllText(unrelated, "{\"name\":\"other\",\"version\":\"changed\"}");
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        Assert.AreEqual(first, adapter.GenerationIdentity, "unrelated nested metadata is ignored");
        File.WriteAllText(metadata, "{\"name\":\"@agentclientprotocol/codex-acp\",\"version\":\"22\"}");
        adapter.RefreshGenerationIdentity(); adapter.RefreshGenerationIdentity();
        Assert.AreNotEqual(first, adapter.GenerationIdentity, "the linked package update changes identity");
    }
}
