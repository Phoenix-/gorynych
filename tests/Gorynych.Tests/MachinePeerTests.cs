using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class MachinePeerTests
{
    static JsonObject Init(string? machine = null) => new()
    {
        ["protocolVersion"] = 1,
        ["clientCapabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
        ["_meta"] = machine is null ? new JsonObject() : new JsonObject { ["gorynych/peer"] = true, ["gorynych/machine"] = machine },
    };

    [TestMethod]
    public void CliAddsListsAndRemovesACommand()
    {
        var dir = TestDirs.New();
        Assert.AreEqual(0, PeerCommand.Manage(CommandLine.Parse(["peer", "add", "--data", dir, "--env", "K=", "work", "--", "ssh", "-T", "work", "Gorynych.Service.exe peer"])));
        var entry = PeerConfiguration.Read(PeerConfiguration.PathIn(dir)).Single();
        Assert.AreEqual("work", entry.Name);
        CollectionAssert.AreEqual(new[] { "-T", "work", "Gorynych.Service.exe peer" }, entry.Args.ToArray());
        Assert.AreEqual("", entry.Env.Single().Value);
        Assert.AreEqual(0, PeerCommand.Manage(CommandLine.Parse(["peer", "list", "--data", dir])));
        Assert.AreEqual(1, PeerCommand.Manage(CommandLine.Parse(["peer", "add", "--data", dir, "WORK", "--", "ssh"])));
        Assert.AreEqual(0, PeerCommand.Manage(CommandLine.Parse(["peer", "remove", "--data", dir, "work"])));
        Assert.AreEqual(0, PeerConfiguration.Read(PeerConfiguration.PathIn(dir)).Count);
        Assert.AreEqual(0, PeerCommand.Manage(CommandLine.Parse(["peer", "add", "--data", dir, "work", "--", "ssh", "-T", "work", "Gorynych.Service.exe peer"])));
        CollectionAssert.AreEqual(new[] { "-T", "work", "Gorynych.Service.exe peer" }, PeerConfiguration.Read(PeerConfiguration.PathIn(dir)).Single().Args.ToArray());
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["peer", "add", "--data", dir]));
        Assert.IsNull(CommandLine.Parse(["peer", "--pipe", "p"]).Action);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task PipeHandshakeReplacesOldConnectionAndSeparatesMethods()
    {
        var adapter = new ScriptedAdapter("fake", (agent, req, ct) => Task.FromResult<JsonNode?>(ScriptedAgent.Init()));
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", MachineName = "home" }, [adapter]);
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var listener = PipeListener.RunAsync(conductor, pipe, stop.Token);
        try
        {
            await using var first = await Connect(pipe);
            var result = await first.SendRequestAsync("initialize", Init("work"));
            Assert.AreEqual(true, (bool?)result?["_meta"]?["gorynych/peer"]);
            Assert.AreEqual("home", (string?)result?["_meta"]?["gorynych/machine"]);
            var refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => first.SendRequestAsync("session/list", new JsonObject()));
            Assert.AreEqual(JsonRpcException.MethodNotFound, refused.Code);
            await using var replacement = await Connect(pipe);
            await replacement.SendRequestAsync("initialize", Init("WORK"));
            await first.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => replacement.SendRequestAsync("session/list", new JsonObject()));
            Assert.AreEqual(JsonRpcException.MethodNotFound, refused.Code);
            await using var self = await Connect(pipe);
            var selfError = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => self.SendRequestAsync("initialize", Init("home")));
            StringAssert.Contains(selfError.Message, "this machine");
            await using var ordinary = await Connect(pipe);
            await ordinary.SendRequestAsync("initialize", Init());
            refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ordinary.SendRequestAsync("_gorynych/peer/send", new JsonObject { ["sessionId"] = "x" }));
            Assert.AreEqual(JsonRpcException.MethodNotFound, refused.Code);
        }
        finally { stop.Cancel(); await listener; }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task MutualDialConfigurationRefusesIncomingHandshake()
    {
        var dir = TestDirs.New();
        PeerConfiguration.Write(PeerConfiguration.PathIn(dir), [new PeerEntry("work", "nonexistent-peer-command", [], [])]);
        var adapter = new ScriptedAdapter("fake", (agent, req, ct) => Task.FromResult<JsonNode?>(ScriptedAgent.Init()));
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "test", MachineName = "home" }, [adapter]);
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var listener = PipeListener.RunAsync(conductor, pipe, stop.Token);
        try
        {
            await using var incoming = await Connect(pipe);
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => incoming.SendRequestAsync("initialize", Init("work")));
            StringAssert.Contains(error.Message, "configure only one side to dial");
        }
        finally { stop.Cancel(); await listener; }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task OutgoingBridgeConnectsReconnectsAndStopsItsChild()
    {
        var adapter = new ScriptedAdapter("fake", (agent, req, ct) => Task.FromResult<JsonNode?>(ScriptedAgent.Init()));
        await using var remote = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "remote", MachineName = "work" }, [adapter]);
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var listener = PipeListener.RunAsync(remote, pipe, stop.Token);
        var dir = TestDirs.New();
        var executable = Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service"));
        PeerConfiguration.Write(PeerConfiguration.PathIn(dir), [new PeerEntry("work", executable, ["peer", "--pipe", pipe, "--data", TestDirs.New()], [])]);
        var local = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "local", MachineName = "home" }, [adapter]);
        try
        {
            var first = await WaitPeer(local, p => (bool?)p["connected"] == true);
            var pid = (int)first["processId"]!;
            using (var child = Process.GetProcessById(pid)) child.Kill();
            var second = await WaitPeer(local, p => (bool?)p["connected"] == true && (int?)p["processId"] != pid);
            var secondPid = (int)second["processId"]!;
            var incoming = await WaitPeer(remote, p => (string?)p["name"] == "home" && (bool?)p["connected"] == true);
            Assert.AreEqual("incoming", (string?)incoming["direction"]);
            var reverse = remote.MachineConnection("home")!;
            foreach (var method in new[] { "session/new", "session/prompt", "_gorynych/restart", "fs/read_text_file", "_gorynych/send_message" })
            {
                var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reverse.SendRequestAsync(method, new JsonObject { ["sessionId"] = "x" }));
                Assert.AreEqual(JsonRpcException.MethodNotFound, error.Code);
            }
            Assert.IsNotNull((await reverse.SendRequestAsync("_gorynych/peer/sessions", new JsonObject()))?["sessions"]);
            var service = StatusCommand.Report("p", dir, local.Status(), [] )["service"];
            Assert.AreEqual("work", (string?)service?["machinePeers"]?[0]?["name"]);
            await local.DisposeAsync();
            Assert.ThrowsExactly<ArgumentException>(() => Process.GetProcessById(secondPid));
        }
        finally { await local.DisposeAsync(); stop.Cancel(); await listener; }
    }

    [TestMethod]
    public async Task BridgeFiltersPipelinedAcpMethodsAndRejectsPlainInitialization()
    {
        static MemoryStream Data(string text) => new(System.Text.Encoding.UTF8.GetBytes(text));
        await using var output = new MemoryStream();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => PeerCommand.RelayPeerInputAsync(
            Data("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{}}\n"), output, CancellationToken.None));
        Assert.AreEqual(0L, output.Length);
        var peerInit = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"_meta\":{\"gorynych/peer\":true,\"gorynych/machine\":\"work\"}}}";
        await using var filtered = new MemoryStream();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => PeerCommand.RelayPeerInputAsync(
            Data(peerInit + "\n{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"session/new\",\"params\":{}}\n"), filtered, CancellationToken.None));
        Assert.AreEqual(peerInit + "\n", System.Text.Encoding.UTF8.GetString(filtered.ToArray()));
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task BridgeProcessRejectsPlainAcpInitialization()
    {
        var adapter = new ScriptedAdapter("fake", (agent, req, ct) => Task.FromResult<JsonNode?>(ScriptedAgent.Init()));
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", MachineName = "home" }, [adapter]);
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(); var listener = PipeListener.RunAsync(conductor, pipe, stop.Token);
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service")))
        { ArgumentList = { "peer", "--pipe", pipe, "--data", TestDirs.New() }, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            await using var rpc = new JsonRpcConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, "plain-acp-test"); rpc.Start();
            await Assert.ThrowsExactlyAsync<IOException>(() => rpc.SendRequestAsync("initialize", Init()).WaitAsync(TimeSpan.FromSeconds(10)));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreNotEqual(0, process.ExitCode);
        }
        finally { if (!process.HasExited) process.Kill(); await process.WaitForExitAsync(); stop.Cancel(); await listener; }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task DirectoryTimeoutClosesConnectionAndCancelsUnansweredRpc()
    {
        using var stop = new CancellationTokenSource();
        var link = new DuplexLink(); var canceled = 0; var active = 0; var maxActive = 0;
        await using var server = new JsonRpcConnection(link.AgentEnd.Input, link.AgentEnd.Output, "hung-peer");
        server.RequestHandler = async (request, ct) =>
        {
            var n = Interlocked.Increment(ref active); maxActive = Math.Max(maxActive, n);
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); return null; }
            catch (OperationCanceledException) { Interlocked.Increment(ref canceled); throw; }
            finally { Interlocked.Decrement(ref active); }
        };
        server.Start();
        await using var client = new JsonRpcConnection(link.ClientEnd.Input, link.ClientEnd.Output, "directory-client"); client.Start();
        var directory = new PeerDirectory("work", stop.Token, TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(40));
        directory.Bind(client);
        await LinkHarness.Until(() => client.IsClosed, "hung connection closed").WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await LinkHarness.Until(() => Volatile.Read(ref active) == 0, "no unanswered requests remain").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsLessThanOrEqualTo(1, maxActive);
        Assert.IsTrue((bool?)directory.Snapshot()["stale"] == true);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task DirectoryTimeoutClosesConnectionWhenPeerNeverReads()
    {
        using var stop = new CancellationTokenSource();
        var link = new DuplexLink();
        await using var client = new JsonRpcConnection(link.ClientEnd.Input, link.ClientEnd.Output, "blocked-directory-client");
        client.Start();
        // Fill the bounded pipe, leaving the write gate held and without a peer reader.
        var blocked = client.SendNotificationAsync("test/fill", new JsonObject { ["payload"] = new string('x', 1024 * 1024) });
        await Task.Delay(100);
        Assert.IsFalse(blocked.IsCompleted);
        var directory = new PeerDirectory("work", stop.Token, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(40));
        directory.Bind(client);
        await LinkHarness.Until(() => client.IsClosed, "blocked link closed").WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsExactlyAsync<IOException>(async () => await blocked.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsTrue((bool?)directory.Snapshot()["stale"] == true);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task OutgoingNameMismatchRemainsDisconnectedAndExplainsWhy()
    {
        var adapter = new ScriptedAdapter("fake", (agent, req, ct) => Task.FromResult<JsonNode?>(ScriptedAgent.Init()));
        await using var remote = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "remote", MachineName = "work" }, [adapter]);
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var listener = PipeListener.RunAsync(remote, pipe, stop.Token);
        var dir = TestDirs.New();
        PeerConfiguration.Write(PeerConfiguration.PathIn(dir), [new PeerEntry("wrong", Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service")), ["peer", "--pipe", pipe, "--data", TestDirs.New()], [])]);
        try
        {
            await using var local = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "local", MachineName = "home" }, [adapter]);
            var peer = await WaitPeer(local, p => ((string?)p["lastError"])?.Contains("identity mismatch") == true);
            Assert.AreEqual(false, (bool?)peer["connected"]);
        }
        finally { stop.Cancel(); await listener; }
    }

    [TestMethod]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task BothDirectoriesRefreshPageAndKeepStaleSnapshotAfterDrop()
    {
        var adapter = new ScriptedAdapter("fake", (agent, req, ct) => Task.FromResult<JsonNode?>(ScriptedAgent.Init()));
        await using var remote = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "remote", MachineName = "work", ListPageSize = 1 }, [adapter]);
        remote.Store.Update("work-1", "fake", r => { r.Title = "work one"; r.Cwd = "C:/work"; });
        remote.Store.Update("work-2", "fake", r => { r.Title = "work two"; r.Cwd = "C:/work"; });
        remote.Store.Update("work-hidden", "fake", r => { r.Title = "archived"; r.Archived = true; });
        remote.Store.Update("work-empty", "fake", r => r.Cwd = "C:/work");
        remote.Store.Update("work-draft", "fake", r => { r.Title = "draft"; r.Draft = true; });
        remote.Store.Update("work-deleted", "fake", r => { r.Title = "deleted"; r.Deleted = true; });
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var listener = PipeListener.RunAsync(remote, pipe, stop.Token);
        var dir = TestDirs.New();
        PeerConfiguration.Write(PeerConfiguration.PathIn(dir), [new PeerEntry("work", Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service")), ["peer", "--pipe", pipe, "--data", TestDirs.New()], [])]);
        var local = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "local", MachineName = "home", ListPageSize = 1 }, [adapter]);
        try
        {
            local.Store.Update("home-1", "fake", r => { r.Title = "home one"; r.Cwd = "C:/home"; });
            var work = await WaitDirectory(local, "work", d => (bool?)d["stale"] == false && ((JsonArray)d["sessions"]!).Count == 2);
            CollectionAssert.AreEquivalent(new[] { "work-1", "work-2" }, ((JsonArray)work["sessions"]!).Select(s => (string)s!["session_id"]!).ToArray());
            var localIds = ((JsonArray)(await remote.PeerListAsync(null, false, CancellationToken.None))["sessions"]!).Select(s => (string)s!["session_id"]!).ToArray();
            CollectionAssert.AreEquivalent(localIds, ((JsonArray)work["sessions"]!).Select(s => (string)s!["session_id"]!).ToArray());
            Assert.IsFalse(localIds.Contains("work-empty"));
            // Let the earlier overlay notices drain before testing the journal-only change.
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            // This untitled non-draft gains its first turn without any overlay update. The journal
            // must invalidate the peer's directory, and both list paths must now agree.
            await remote.Feed("work-empty").PublishAsync(new JsonObject { ["sessionUpdate"] = "user_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = "first turn" } }, null, () => { });
            work = await WaitDirectory(local, "work", d => (bool?)d["stale"] == false && ((JsonArray)d["sessions"]!).Count == 3);
            localIds = ((JsonArray)(await remote.PeerListAsync(null, false, CancellationToken.None))["sessions"]!).Select(s => (string)s!["session_id"]!).ToArray();
            CollectionAssert.AreEquivalent(localIds, ((JsonArray)work["sessions"]!).Select(s => (string)s!["session_id"]!).ToArray());
            Assert.IsTrue(localIds.Contains("work-empty"));
            remote.Store.Update("work-empty", "fake", r => r.Archived = true);
            var home = await WaitDirectory(remote, "home", d => (bool?)d["stale"] == false && ((JsonArray)d["sessions"]!).Count == 1);
            Assert.AreEqual("home-1", (string?)home["sessions"]?[0]?["session_id"]);
            remote.Store.Update("work-2", "fake", r => r.Archived = true);
            remote.Store.Update("work-1", "fake", r => r.Title = "changed");
            work = await WaitDirectory(local, "work", d => (bool?)d["stale"] == false && ((JsonArray)d["sessions"]!).Count == 1 && (string?)d["sessions"]?[0]?["title"] == "changed");
            Assert.AreEqual("work", (string?)work["sessions"]?[0]?["machine"]);
            var list = await local.PeerListAsync(null, true, CancellationToken.None);
            var rendered = PeersServer.ListAgentsText(list);
            StringAssert.Contains(rendered, "Remote sessions");
            StringAssert.Contains(rendered, "work-1");
            StringAssert.Contains(rendered, "send_message reaches these sessions");
            Assert.IsFalse(rendered.Contains("work-hidden", StringComparison.Ordinal));
            Assert.IsFalse(rendered.Contains("work-2", StringComparison.Ordinal));
            await local.DisposeAsync();
            home = await WaitDirectory(remote, "home", d => (bool?)d["connected"] == false && (bool?)d["stale"] == true);
            Assert.AreEqual("home-1", (string?)home["sessions"]?[0]?["session_id"]);
            rendered = PeersServer.ListAgentsText(await remote.PeerListAsync(null, false, CancellationToken.None));
            StringAssert.Contains(rendered, "unreachable since");
            StringAssert.Contains(rendered, "stale");
        }
        finally { await local.DisposeAsync(); stop.Cancel(); await listener; }
    }

    static async Task<JsonObject> WaitDirectory(Conductor conductor, string machine, Func<JsonObject, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var list = await conductor.PeerListAsync(null, false, timeout.Token);
            var row = ((JsonArray)list["remoteMachines"]!).OfType<JsonObject>().FirstOrDefault(d => (string?)d["machine"] == machine && predicate(d));
            if (row is not null) return row;
            await Task.Delay(50, timeout.Token);
        }
    }

    static async Task<JsonObject> WaitPeer(Conductor conductor, Func<JsonObject, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var row = ((JsonArray)conductor.Status()["machinePeers"]!).OfType<JsonObject>().FirstOrDefault(predicate);
            if (row is not null) return row;
            await Task.Delay(50, timeout.Token);
        }
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task BridgePassesHandshakeToTheLocalPipe()
    {
        var adapter = new ScriptedAdapter("fake", (agent, req, ct) => Task.FromResult<JsonNode?>(ScriptedAgent.Init()));
        await using var conductor = new Conductor(new ConductorOptions { DataDirectory = TestDirs.New(), ServiceId = "test", MachineName = "home" }, [adapter]);
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var listener = PipeListener.RunAsync(conductor, pipe, stop.Token);
        var executable = Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service"));
        using var process = Process.Start(new ProcessStartInfo(executable) { ArgumentList = { "peer", "--pipe", pipe, "--data", TestDirs.New() },
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            await using var rpc = new JsonRpcConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, "bridge-test");
            rpc.Start();
            var result = await rpc.SendRequestAsync("initialize", Init("work")).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual("home", (string?)result?["_meta"]?["gorynych/machine"]);
        }
        finally
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync();
            stop.Cancel(); await listener;
        }
    }

    static async Task<JsonRpcConnection> Connect(string pipe)
    {
        var stream = await ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(5)) ?? throw new IOException("Pipe unavailable");
        var rpc = new JsonRpcConnection(stream, stream, "test"); rpc.Start(); return rpc;
    }
}
