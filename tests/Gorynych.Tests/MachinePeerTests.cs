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
        Assert.AreEqual(0, PeerCommand.Manage(CommandLine.Parse(["peer", "add", "--data", dir, "--env", "K=", "--", "work", "ssh", "-T", "work", "Gorynych.Service.exe peer"])));
        var entry = PeerConfiguration.Read(PeerConfiguration.PathIn(dir)).Single();
        Assert.AreEqual("work", entry.Name);
        CollectionAssert.AreEqual(new[] { "-T", "work", "Gorynych.Service.exe peer" }, entry.Args.ToArray());
        Assert.AreEqual("", entry.Env.Single().Value);
        Assert.AreEqual(0, PeerCommand.Manage(CommandLine.Parse(["peer", "list", "--data", dir])));
        Assert.AreEqual(1, PeerCommand.Manage(CommandLine.Parse(["peer", "add", "--data", dir, "--", "WORK", "ssh"])));
        Assert.AreEqual(0, PeerCommand.Manage(CommandLine.Parse(["peer", "remove", "--data", dir, "work"])));
        Assert.AreEqual(0, PeerConfiguration.Read(PeerConfiguration.PathIn(dir)).Count);
        Assert.ThrowsExactly<UsageException>(() => CommandLine.Parse(["peer", "add", "--data", dir]));
        Assert.IsNull(CommandLine.Parse(["peer", "--pipe", "p"]).Action);
    }

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task PipeHandshakeRejectsDuplicateAndSeparatesMethods()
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
            await using var duplicate = await Connect(pipe);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => duplicate.SendRequestAsync("initialize", Init("WORK")));
            await using var ordinary = await Connect(pipe);
            await ordinary.SendRequestAsync("initialize", Init());
            refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ordinary.SendRequestAsync("_gorynych/peer/send", new JsonObject { ["sessionId"] = "x" }));
            Assert.AreEqual(JsonRpcException.MethodNotFound, refused.Code);
        }
        finally { stop.Cancel(); await listener; }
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
        using var process = Process.Start(new ProcessStartInfo(executable) { ArgumentList = { "peer", "--pipe", pipe },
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
