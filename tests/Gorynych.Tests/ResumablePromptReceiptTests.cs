using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Acp.Link;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class ResumablePromptReceiptTests
{
    [TestMethod]
    [DataRow("Handed", "response")]
    [DataRow("Handed", "write")]
    [DataRow("Cancelled", "response")]
    [DataRow("Legacy", "response")]
    [DataRow("Missing", "response")]
    [DataRow("Missing", "write")]
    [DataRow("Pending", "response")]
    [DataRow("InvalidState", "response")]
    [DataRow("EmptyId", "response")]
    [DataRow("Corrupt", "response")]
    [DataRow("Expired", "response")]
    [DataRow("OtherKey", "response")]
    [DataRow("Handed", "flush")]
    [DataRow("Missing", "flush")]
    public async Task ReconnectOnlyReturnsAConfirmedReceiptWithoutResubmitting(string state, string fault)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        var firstDir = TestDirs.New();
        var nextDir = TestDirs.New();
        Conductor Start(string dir) => new(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "receipt-loss", AcpV2 = true,
        }, [agent]);
        await using var first = Start(firstDir);
        await using var link = new LinkHarness(first);
        var init = await link.Zed.SendRequestAsync("initialize", JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"client","version":"1"}}"""), ct);
        Assert.IsNull(init?["capabilities"]?["_meta"]?[GorynychProtocol.CapPromptReceipt]);
        var session = await link.NewSessionAsync();
        var writeFault = fault is "write" or "flush";
        if (fault == "flush")
        {
            first.Feed(session).Clients().Single().Notify(GorynychProtocol.MethodRestarting, new JsonObject { ["restart"] = 1 });
            await LinkHarness.Until(() => link.Log().Contains("new prompts wait"), "bridge holding new prompts").WaitAsync(ct);
        }
        else link.Current.PauseLink();
        var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (writeFault)
            link.Current.AfterWriteToService(async line =>
            {
                if ((string?)JsonNode.Parse(line)?["method"] != "session/prompt") return;
                await fail.Task.WaitAsync(ct);
                throw new IOException("Write failed after delivery");
            });
        var request = new JsonObject
        {
            ["sessionId"] = session, ["idempotencyKey"] = "Client-Key",
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "only once" }),
        };
        var reply = link.Zed.SendRequestAsync("session/prompt", request, ct);
        if (fault == "flush")
        {
            // The bridge reads this later request after queuing the prompt.
            await link.Zed.SendRequestAsync("session/list", new JsonObject(), ct);
            Assert.AreEqual(0, agent.Prompts.Count);
            link.Current.HoldBackFromLink(line => line.StartsWith('{') && JsonNode.Parse(line)?["result"]?["messageId"] is not null);
            first.Feed(session).Clients().Single().Notify(GorynychProtocol.MethodRestartAborted, new JsonObject { ["restart"] = 1 });
        }
        await LinkHarness.Until(() => agent.Prompts.Count == 1 && !first.Feed(session).ClientTurn, "first turn ended").WaitAsync(ct);
        var original = (string)first.Feed(session).Journal.ReadAll()
            .Single(row => (string?)row["sessionUpdate"] == "user_message_chunk")["messageId"]!;
        // A new service has the same address. Neither a missing journal nor
        // a missing receipt authorizes a second submission by the bridge.
        var receipt = SessionJournal.FileNameFor(session) + ".prompt-receipts.json";
        var copy = Path.Combine(nextDir, "journal", receipt);
        string? before = null;
        if (state != "Missing")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(firstDir, "journal", receipt)))!.AsObject();
            var row = saved.Single().Value!.AsObject();
            if (state == "Legacy")
            {
                row.Remove("state");
                row["handed"] = true;
            }
            if (state == "InvalidState") { row["state"] = true; row["handed"] = true; }
            if (state == "EmptyId") row["messageId"] = " ";
            if (state == "Expired") row["updatedAt"] = 0;
            if (state == "OtherKey") saved = new JsonObject { ["steer:" + saved.Single().Key] = row.DeepClone() };
            if (state is "Pending" or "Cancelled") row["state"] = state;
            before = state == "Corrupt" ? "{" : saved.ToJsonString();
            File.WriteAllText(copy, before);
        }
        await using var second = Start(nextDir);
        second.Store.Update(session, agent.Name, r => { r.Draft = false; r.Cwd = Path.GetTempPath(); }, durable: true);
        link.Service = second;
        if (writeFault) fail.SetResult();
        else link.Break();
        var outcome = await Task.WhenAny(reply, Task.Delay(Timeout.Infinite, ct));
        Assert.AreSame(reply, outcome, link.Log());
        Assert.AreEqual(1, agent.Prompts.Count, "A reconnect must never resubmit to the agent.");
        var lines = link.Sent().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!).ToArray();
        Assert.AreEqual(1, lines.Count(row => (string?)row["method"] == "session/prompt"));
        var lookup = lines.Single(row => (string?)row["method"] == GorynychProtocol.MethodPromptReceipt);
        Assert.IsTrue(JsonNode.DeepEquals(new JsonObject
        {
            ["sessionId"] = session, ["idempotencyKey"] = "Client-Key",
        }, lookup["params"]));
        Assert.AreEqual(before, File.Exists(copy) ? File.ReadAllText(copy) : null, "A lookup must leave the receipt store unchanged.");
        if (state is "Handed" or "Cancelled" or "Legacy") Assert.AreEqual(original, (string?)(await reply)?["messageId"]);
        else
        {
            var uncertain = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => reply);
            StringAssert.Contains(uncertain.Message, "may or may not have been carried out");
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PrivateLookupRequiresTheV2BridgeAndAnOpenSession(bool bridge)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var conductor = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "receipt", AcpV2 = true,
        }, [agent]);
        var wire = new Wire(conductor, "receipt-client");
        await using var rpc = new JsonRpcConnection(wire.LinkEnd.Input, wire.LinkEnd.Output, "client");
        rpc.Start();
        var offer = JsonNode.Parse("""{"protocolVersion":2,"info":{"name":"client","version":"1"}}""")!;
        if (bridge) offer["_meta"] = new JsonObject { [GorynychProtocol.CapLink] = GorynychProtocol.LinkVersion };
        var accepted = await rpc.SendRequestAsync("initialize", offer, ct);
        Assert.AreEqual(bridge, (bool?)accepted?["capabilities"]?["_meta"]?[GorynychProtocol.CapPromptReceipt] == true);
        Task<JsonNode?> Lookup(string id, string? key) => rpc.SendRequestAsync(GorynychProtocol.MethodPromptReceipt,
            new JsonObject { ["sessionId"] = id, ["idempotencyKey"] = key }, ct);
        var failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Lookup("missing", "key"));
        Assert.AreEqual(bridge ? -32002 : JsonRpcException.MethodNotFound, failure.Code);
        var created = await rpc.SendRequestAsync("session/new", new JsonObject
        {
            ["cwd"] = Path.GetTempPath(), ["mcpServers"] = new JsonArray(),
        }, ct);
        var session = (string)created!["sessionId"]!;
        if (bridge)
        {
            foreach (var invalid in new string?[] { null, "", new('x', 256) })
                Assert.AreEqual(JsonRpcException.InvalidParams, (await Assert.ThrowsExactlyAsync<JsonRpcException>(
                    () => Lookup(session, invalid))).Code);
            Assert.AreEqual(0, (await Lookup(session, "key"))!.AsObject().Count);
        }
        else
            Assert.AreEqual(JsonRpcException.MethodNotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(
                () => Lookup(session, "key"))).Code);
        Assert.AreEqual(0, agent.Prompts.Count);
    }

    [TestMethod]
    [DataRow(false, true, "unsupported")]
    [DataRow(true, false, "unsupported")]
    [DataRow(true, true, "resume-failed")]
    [DataRow(true, true, "rejected")]
    [DataRow(true, true, "empty-id")]
    [DataRow(true, true, "lost-lookup")]
    public async Task LookupNeedsBothServicesAndAnActiveSession(bool firstSupports, bool nextSupports, string mode)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        var pipes = new[] { new DuplexLink(), new DuplexLink(), new DuplexLink() };
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookedUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = 0;
        var lookups = 0;
        JsonRpcConnection Serve(int index)
        {
            var (read, write) = pipes[index].AgentEnd;
            var service = new JsonRpcConnection(read, write, "receipt test")
            {
                RequestHandler = async (request, token) =>
                {
                    switch (request.Method)
                    {
                        case "initialize":
                            var meta = new JsonObject();
                            if (index == 0 ? firstSupports : nextSupports) meta[GorynychProtocol.CapPromptReceipt] = true;
                            return new JsonObject
                            {
                                ["protocolVersion"] = 2,
                                ["capabilities"] = new JsonObject { ["session"] = new JsonObject(), ["_meta"] = meta },
                            };
                        case "session/new":
                            return new JsonObject { ["sessionId"] = "test" };
                        case "session/resume" when mode != "resume-failed":
                            return new JsonObject();
                        case "session/prompt":
                            if (Interlocked.Increment(ref prompts) != 1) return new JsonObject { ["messageId"] = "duplicate" };
                            sent.TrySetResult();
                            await Task.Delay(Timeout.Infinite, token);
                            break;
                        case GorynychProtocol.MethodPromptReceipt:
                            Interlocked.Increment(ref lookups);
                            if (mode == "lost-lookup" && index == 1)
                            {
                                lookedUp.TrySetResult();
                                await Task.Delay(Timeout.Infinite, token);
                            }
                            if (mode == "rejected") break;
                            return new JsonObject { ["messageId"] = mode == "empty-id" ? " " : "original" };
                    }
                    throw new JsonRpcException(JsonRpcException.MethodNotFound, request.Method);
                },
            };
            service.Start();
            return service;
        }

        await using var first = Serve(0);
        await using var second = Serve(1);
        await using var third = Serve(2);
        var peer = new DuplexLink();
        var connects = 0;
        var bridge = new ResumableLink(peer.AgentEnd.Input, peer.AgentEnd.Output,
            _ => Task.FromResult(pipes[Interlocked.Increment(ref connects)].ClientEnd),
            new ResumableLinkOptions { RetryDelays = [TimeSpan.FromMilliseconds(10)] });
        var running = bridge.RunAsync(pipes[0].ClientEnd);
        await using var client = new JsonRpcConnection(peer.ClientEnd.Input, peer.ClientEnd.Output, "client");
        client.Start();
        await client.SendRequestAsync("initialize", new JsonObject { ["protocolVersion"] = 2 }, ct);
        await client.SendRequestAsync("session/new", new JsonObject(), ct);
        var response = client.SendRequestAsync("session/prompt", new JsonObject
        {
            ["sessionId"] = "test", ["idempotencyKey"] = "key",
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "secret" }),
        }, ct);
        await sent.Task.WaitAsync(ct);
        await first.DisposeAsync();
        if (mode == "lost-lookup")
        {
            await lookedUp.Task.WaitAsync(ct);
            await second.DisposeAsync();
            Assert.AreEqual("original", (string?)(await response.WaitAsync(ct))?["messageId"]);
        }
        else
        {
            var error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => response.WaitAsync(ct));
            StringAssert.Contains(error.Message, "may or may not have been carried out");
        }
        await client.DisposeAsync();
        await running.WaitAsync(ct);
        Assert.AreEqual(1, prompts);
        Assert.AreEqual(mode switch { "lost-lookup" => 2, "rejected" or "empty-id" => 1, _ => 0 }, lookups);
    }
}
