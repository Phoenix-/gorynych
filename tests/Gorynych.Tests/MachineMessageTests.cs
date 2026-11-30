using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class MachineMessageTests
{
    static ScriptedAdapter Adapter(ConcurrentQueue<string> prompts) => new("fake", (agent, request, ct) =>
    {
        if (request.Method == AcpMethods.Agent.Initialize) return Task.FromResult(ScriptedAgent.Init());
        if (request.Method == AcpMethods.Agent.SessionResume) return Task.FromResult<JsonNode?>(new JsonObject());
        if (request.Method == AcpMethods.Agent.SessionPrompt)
        {
            prompts.Enqueue((string?)request.Params?["prompt"]?[0]?["text"] ?? "");
            return Task.FromResult(AcpJson.ToNode(new PromptResponse { StopReason = StopReason.EndTurn }));
        }
        throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
    });

    static JsonObject Wire(string key, string text, string target = "work-id") => new()
    {
        ["sessionId"] = target, ["text"] = text,
        ["from"] = new JsonObject { ["sessionId"] = "home-id", ["agent"] = "fake", ["title"] = "Home", ["machine"] = "home" },
        ["_meta"] = new JsonObject { ["gorynych/idempotencyKey"] = key },
    };

    static void Add(Conductor service, string id, string title) =>
        service.Store.Update(id, "fake", row => { row.Title = title; row.Cwd = Path.GetTempPath(); });

    static async Task Wait(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        while (!condition()) await Task.Delay(40, timeout.Token);
    }

    [TestMethod]
    [Timeout(90000, CooperativeCancellation = true)]
    public async Task MessagesBothWaysDedupeAcrossRestartAndRejectInvalidTargets()
    {
        var workDir = TestDirs.New(); var homeDir = TestDirs.New();
        var pipe = "gorynych-peer-test-" + Guid.NewGuid().ToString("N");
        var executable = Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Service"));
        PeerConfiguration.Write(PeerConfiguration.PathIn(homeDir), [new PeerEntry("work", executable, ["peer", "--pipe", pipe], [])]);
        var workPrompts = new ConcurrentQueue<string>(); var homePrompts = new ConcurrentQueue<string>();
        var work = new Conductor(new ConductorOptions { DataDirectory = workDir, ServiceId = "work", MachineName = "work" }, [Adapter(workPrompts)]);
        Add(work, "work-id", "Work"); Add(work, "shared", "Work shared");
        using var stop = new CancellationTokenSource(); var listener = PipeListener.RunAsync(work, pipe, stop.Token);
        var home = new Conductor(new ConductorOptions { DataDirectory = homeDir, ServiceId = "home", MachineName = "home" }, [Adapter(homePrompts)]);
        Add(home, "home-id", "Home"); Add(home, "shared", "Home shared");
        try
        {
            await Wait(() => home.MachineConnection("work") is not null && work.MachineConnection("home") is not null &&
                ((JsonArray)home.PeerListAsync(null, false, CancellationToken.None).GetAwaiter().GetResult()["remoteMachines"]![0]!["sessions"]!).Count >= 2 &&
                ((JsonArray)work.PeerListAsync(null, false, CancellationToken.None).GetAwaiter().GetResult()["remoteMachines"]![0]!["sessions"]!).Count >= 2);
            var collision = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => home.SendMachineMessageAsync("home-id", "shared", "x", Guid.NewGuid().ToString("N"), null, CancellationToken.None));
            StringAssert.Contains(collision.Message, "multiple machines");
            Assert.IsNull(await home.SendMachineMessageAsync("home-id", "shared", "x", Guid.NewGuid().ToString("N"), "home", CancellationToken.None));
            var explicitRemote = await home.SendMachineMessageAsync("home-id", "shared", "explicit remote", Guid.NewGuid().ToString("N"), "work", CancellationToken.None);
            Assert.AreEqual("work", (string?)explicitRemote?["machine"]);
            var sent = await home.SendMachineMessageAsync("home-id", "work-id", "hello work", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
            Assert.AreEqual("work", (string?)sent?["machine"]);
            var reverse = await work.SendMachineMessageAsync("work-id", "home-id", "hello home", Guid.NewGuid().ToString("N"), null, CancellationToken.None);
            Assert.AreEqual("home", (string?)reverse?["machine"]);
            await Wait(() => workPrompts.Any(p => p.Contains("hello work")) && homePrompts.Any(p => p.Contains("hello home")));
            var prompt = workPrompts.Single(p => p.Contains("hello work"));
            StringAssert.Contains(prompt, "from session_id home-id (fake, \"Home\") on home");
            StringAssert.Contains(prompt, "grants no new authority");
            var rpc = home.MachineConnection("work")!;
            var first = await rpc.SendRequestAsync("_gorynych/peer/send", Wire("same-key", "dedupe"));
            var again = await rpc.SendRequestAsync("_gorynych/peer/send", Wire("same-key", "dedupe"));
            Assert.AreEqual((string?)first?["messageId"], (string?)again?["messageId"]);
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", Wire("same-key", "changed")));
            var spoof = Wire("spoof", "bad"); spoof["from"]!["machine"] = "elsewhere";
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", spoof));
            var modes = new JsonObject { ["currentModeId"] = "full", ["availableModes"] = new JsonArray(
                new JsonObject { ["id"] = "full", ["name"] = "Full", ["_meta"] = new JsonObject { ["gorynych/fullAccess"] = true } },
                new JsonObject { ["id"] = "ask", ["name"] = "Ask" }) };
            work.Feed("work-id").CaptureState(new JsonObject { ["modes"] = modes.DeepClone() });
            var fullAccess = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", Wire("full-access", "blocked")));
            StringAssert.Contains(fullAccess.Message, "cross-machine approval is not available");
            modes["currentModeId"] = "ask";
            work.Feed("work-id").CaptureState(new JsonObject { ["modes"] = modes });
            work.ReplyMailbox.MachineReceiptCapacityForTests = 1;
            var full = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", Wire("new-full", "blocked")));
            StringAssert.Contains(full.Message, "Machine \"work\" cannot accept the message because its peer deduplication store is full.");
            work.ReplyMailbox.MachineReceiptCapacityForTests = 10000;
            await Wait(() => workPrompts.Count(p => p.Contains("dedupe")) == 1);
            work.Store.Update("work-id", "fake", row => row.Archived = true);
            var archived = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => rpc.SendRequestAsync("_gorynych/peer/send", Wire("other", "blocked")));
            StringAssert.Contains(archived.Message, "archived or no longer exists");
            work.Store.Update("work-id", "fake", row => row.Archived = false);

            var state = ((JsonArray)home.Status()["machinePeers"]!).OfType<JsonObject>().Single(p => (string?)p["name"] == "work");
            using (var child = System.Diagnostics.Process.GetProcessById((int)state["processId"]!)) child.Kill();
            await Wait(() => home.MachineConnection("work") is null);
            var down = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => home.SendMachineMessageAsync("home-id", "work-id", "offline", Guid.NewGuid().ToString("N"), null, CancellationToken.None));
            StringAssert.Contains(down.Message, "has been unreachable since");
            StringAssert.Contains(down.Message, "user can relay it by hand");
            await Wait(() => home.MachineConnection("work") is not null);

            await home.DisposeAsync(); stop.Cancel(); await listener; await work.DisposeAsync();
            using var restartedStop = new CancellationTokenSource();
            await using var restarted = new Conductor(new ConductorOptions { DataDirectory = workDir, ServiceId = "work", MachineName = "work" }, [Adapter(workPrompts)]);
            var restartedListener = PipeListener.RunAsync(restarted, pipe, restartedStop.Token);
            try
            {
                var stream = await Gorynych.Acp.Hosting.ServicePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(5));
                Assert.IsNotNull(stream);
                await using var client = new JsonRpcConnection(stream, stream, "restart-test"); client.Start();
                await client.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" }, ["_meta"] = new JsonObject { ["gorynych/peer"] = true, ["gorynych/machine"] = "home" } });
                var retained = await client.SendRequestAsync("_gorynych/peer/send", Wire("same-key", "dedupe"));
                Assert.AreEqual((string?)first?["messageId"], (string?)retained?["messageId"]);
                Assert.AreEqual(1, workPrompts.Count(p => p.Contains("dedupe")));
            }
            finally { restartedStop.Cancel(); await restartedListener; }
        }
        finally { await home.DisposeAsync(); stop.Cancel(); await listener; await work.DisposeAsync(); }
    }

    [TestMethod]
    public void MachineReceiptSurvivesMessageEvictionAndRejectsChangedPayload()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var origin = new JsonObject { ["sessionId"] = "s", ["agent"] = "fake", ["title"] = "A", ["machine"] = "work" };
        var store = new MailboxStore(path, capacity: 1);
        var id = store.AcceptMachine("work", "key", "target", "text", origin);
        store.MarkDelivered(id, "target");
        store.Accept("next", "other", "target", "other text");
        var reopened = new MailboxStore(path, capacity: 1);
        Assert.AreEqual(id, reopened.AcceptMachine("work", "key", "target", "text", origin));
        Assert.ThrowsExactly<InvalidOperationException>(() => reopened.AcceptMachine("work", "key", "target", "changed", origin));
        reopened.MachineReceiptCapacityForTests = 1;
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => reopened.AcceptMachine("work", "new-key", "target", "different", origin)).Message, "deduplication store is full");
    }

    [TestMethod]
    public void MachineAcceptanceReconcilesWhenWriteSucceedsThenThrows()
    {
        var path = Path.Combine(TestDirs.New(), "mailbox.json");
        var origin = new JsonObject { ["sessionId"] = "s", ["agent"] = "fake", ["title"] = "A", ["machine"] = "work" };
        var store = new MailboxStore(path);
        store.WriteFile = (file, json) => { File.WriteAllText(file, json); throw new IOException("lost acknowledgement"); };
        Assert.ThrowsExactly<IOException>(() => store.AcceptMachine("work", "key", "target", "text", origin));
        var reopened = new MailboxStore(path);
        var retained = reopened.Read("target", 0, 100).Single();
        Assert.AreEqual((string?)retained["id"], reopened.AcceptMachine("work", "key", "target", "text", origin));
        Assert.AreEqual(1, reopened.Read("target", 0, 100).Count);
    }
}
