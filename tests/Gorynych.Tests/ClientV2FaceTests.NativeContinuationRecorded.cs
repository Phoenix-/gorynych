using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static Conductor ContinuationHost(string dir, string cwd, string root, IAgentAdapter adapter, NativeIngress ingress,
        bool readOnly = false)
    {
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "native-continue", AcpV2 = true, FollowNativeHistoryForTests = true,
            Hosts = hosts, HostToken = InProcessHosts.Token, NativeHistoryRootForTests = root,
            NativeContinueAdapterForTests = readOnly ? null : adapter.Name, ReplayNativeWorkForTests = true,
        }, [adapter]);
        hosts.Service = service;
        service.Store.Update(root, adapter.Name, r => { r.Draft = false; r.Cwd = cwd; }, durable: true);
        return service;
    }

    static Task ActiveReaders(Conductor service, string name, string root, int count, CancellationToken ct)
    {
        var feed = service.Feed(root);
        return LinkHarness.Until(() => service.Agent(name).RouteOf(root) is { } route && feed.Clients().Length == count &&
            feed.Clients().All(c => feed.HasNativeSubscription(c, route)), "active subscribers").WaitAsync(ct);
    }

    // Play a captured live prompt, preserving the actual reply boundary and all
    // addresses. Only the empty opening before it is synthetic. The saved
    // pre-projection copy is a separate oracle for both clients' live output.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_RECORDED_CLAUDE_TURN")]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_CODEX_TURN")]
    public async Task NativeContinuationRecordedChild(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Requires an offline v2 live recording in " + variable);
            return;
        }
        JsonObject[] Read(string file) => File.ReadLines(Path.Combine(path, file))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(path, "manifest.json")))!;
        Assert.AreEqual(name, (string?)manifest["agent"]);
        var root = (string)manifest["root"]!;
        var id = (string)manifest["id"]!;
        var wire = Read("wire-0.jsonl");
        var expected = Read("source-0.jsonl");
        var answer = wire.Single(row => row.ContainsKey("reply"));
        Assert.IsTrue((string?)answer["reply"] == "session/prompt" && (bool)answer["ok"]!);
        var boundary = Array.IndexOf(wire, answer);
        var child = expected.Select(row => (string)row["sessionId"]!).Where(t => t != root).Distinct().Single();
        var reference = expected.Select(row =>
        {
            var target = (string)row["sessionId"]!;
            Assert.IsFalse((bool)row["history"]!);
            Assert.IsTrue(target == root ? row["owner"] is null : (string?)row["owner"] == root);
            var update = row["update"]!.DeepClone().AsObject();
            if ((string?)update["sessionUpdate"] is "tool_call_update" or "subagent_update" or "terminal_update")
                update.Remove("capabilities");
            return (SessionId: target, Update: update);
        }).ToArray();
        var input = reference.Single(r => r.SessionId == root &&
            (string?)r.Update["sessionUpdate"] is "user_message" or "user_message_chunk").Update;
        Assert.IsTrue(id == (string?)input["messageId"]);
        var text = (string)(input["content"] is JsonArray body ? body[0]! : input["content"]!)["text"]!;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        var calls = new ConcurrentQueue<string>();
        JsonRpcConnection? source = null;
        var ingress = new NativeIngress(4096, 8 << 20);
        Task Emit(string target, JsonObject update) => source!.SendNotificationAsync("session/update", new JsonObject
        {
            ["sessionId"] = target, ["update"] = update.DeepClone(),
        });
        async Task EmitRows(IEnumerable<JsonObject> rows)
        {
            foreach (var row in rows) await Emit((string)row["sessionId"]!, row["update"]!.AsObject());
        }
        var adapter = new V2Upstream(new ScriptedAdapter(name, async (peer, req, _) =>
        {
            source = peer.Rpc;
            calls.Enqueue(req.Method);
            switch (req.Method)
            {
                case "initialize": return AdapterReceiptInit();
                case "session/resume":
                    await Emit(root, new() { ["sessionUpdate"] = "replay_complete" });
                    await Emit(root, FollowRow("""{"sessionUpdate":"state_update","state":"idle","background":[]}"""));
                    return new JsonObject();
                case "session/prompt":
                    await EmitRows(wire.Take(boundary));
                    return new JsonObject { ["messageId"] = id };
                default: throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            }
        }), ingress: ingress);
        var dir = TestDirs.New();
        await using var service = ContinuationHost(dir, dir, root, adapter, ingress);
        await using var a = await ConnectAsync(service, 2, ct, agent: name);
        await using var b = await ConnectAsync(service, 2, ct, agent: name);
        await using var c = await ConnectAsync(service, 2, ct, agent: name);
        Task Open(V2Wire reader) => reader.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
        await Task.WhenAll(Open(a), Open(b));
        await ActiveReaders(service, name, root, 2, ct);
        var reply = await a.Rpc.SendRequestAsync("session/prompt", Prompt(text, root), ct);
        Assert.IsTrue(id == (string?)reply?["messageId"]);
        await EmitRows(wire.Skip(boundary + 1));
        foreach (var client in new[] { a, b })
        {
            await LinkHarness.Until(() => client.Rpc.IsClosed || client.RoutedRows.Count >= 2 + reference.Length,
                "live tree on the subscriber").WaitAsync(ct);
            Assert.IsFalse(client.Rpc.IsClosed, $"Stream closed after {client.RoutedRows.Count - 2} live rows.");
            var live = client.RoutedRows.Skip(2).ToArray();
            Assert.HasCount(reference.Length, live);
            for (int i = 0; i < reference.Length; i++)
                Assert.IsTrue(reference[i].SessionId == live[i].SessionId && JsonNode.DeepEquals(reference[i].Update, live[i].Update),
                    $"Different live row at {i}.");
        }
        await Open(c);
        await ActiveReaders(service, name, root, 3, ct);
        var joined = c.RoutedRows.ToArray();
        foreach (var session in new[] { root, child })
        {
            var local = joined.Where(r => r.SessionId == session).Select(r => r.Update).ToArray();
            int marker = Array.FindIndex(local, u => (string?)u["sessionUpdate"] == "replay_complete");
            Assert.IsTrue(marker > 0 && local.Count(u => (string?)u["sessionUpdate"] == "replay_complete") == 1);
            static bool Work(JsonObject u) => (string?)u["sessionUpdate"] is "session_message" or
                "session_message_chunk" or "tool_call_update" or "user_message_chunk" or "agent_message_chunk";
            var original = reference.Where(r => r.SessionId == session && Work(r.Update)).Select(r => r.Update).ToArray();
            var history = local.Take(marker).Where(Work).ToArray();
            Assert.HasCount(original.Length, history);
            for (int i = 0; i < original.Length; i++)
                Assert.IsTrue(JsonNode.DeepEquals(original[i], history[i]), $"Different work row at {i}.");
            Assert.IsFalse(local.Skip(marker + 1).Any(Work));
            Assert.IsTrue(local.Skip(marker + 1).Any(u => (string?)u["sessionUpdate"] == "state_update" && (string?)u["state"] == "idle"));
        }
        Assert.IsTrue(joined.Any(r => r.SessionId == root && (string?)r.Update["messageId"] == id));
        int declaration = Array.FindIndex(joined, r => (string?)r.Update["sessionUpdate"] == "subagent_update" &&
            (string?)r.Update["sessionId"] == child);
        Assert.IsTrue(declaration >= 0 && declaration < Array.FindIndex(joined, r => r.SessionId == child));
        Assert.IsNull(service.Store.Get(child));
        CollectionAssert.AreEqual(new[] { "initialize", "session/resume", "session/prompt" }, calls.ToArray());
        foreach (var session in new[] { root, child })
            Assert.IsFalse(File.Exists(Path.Combine(dir, "journal", SessionJournal.FileNameFor(session))));
        Console.WriteLine($"{name} recorded live={reference.Length} x2, joined={joined.Length}, one prompt.");
    }
}
