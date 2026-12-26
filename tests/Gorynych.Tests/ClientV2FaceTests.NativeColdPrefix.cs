using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Only the recorded upstream is replayed. Keep every comparison artifact
    // and both transcript stores outside the conductor's new directory.
    [TestMethod]
    [DataRow("complete")]
    [DataRow("omitted")]
    [DataRow("rekeyed")]
    public async Task NativeColdPrefixReplay(string scenario)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_COLD_PREFIX_COPY") is not { Length: > 0 } source)
        {
            Assert.Inconclusive("Set GORYNYCH_COLD_PREFIX_COPY to a stopped three-turn Codex fixture.");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var dir = TestDirs.New();
        var db = Path.Combine(dir, "gorynych.db");
        using (var original = StorageDatabase.OpenReadOnly(Path.Combine(source, "gorynych.db")))
        using (var target = StorageDatabase.Open(db)) original.BackupDatabase(target);
        var sessions = new SessionStore(db);
        var record = sessions.All().Single();
        var root = record.SessionId;
        Assert.AreEqual("codex-acp", record.Agent);
        Assert.IsTrue(record.HostPrompts is not { Count: > 0 });
        Assert.IsNotNull(record.HostSeen);
        var scope = new NativeScope(record.Agent, root);
        sessions.Update(root, scope.Adapter, row =>
        {
            row.HostSeen = null;
            row.OtherHostSeen = null;
            // The original hosts are gone and cannot reconnect to this lab.
            row.HostOf = null;
            row.HostSlot = null;
        }, durable: true);
        var journalDir = Directory.CreateDirectory(Path.Combine(dir, "journal")).FullName;
        var receiptName = SessionJournal.FileNameFor(root) + ".prompt-receipts.json";
        var receiptPath = Path.Combine(journalDir, receiptName);
        File.Copy(Path.Combine(source, "journal", receiptName), receiptPath);
        var receiptBytes = File.ReadAllBytes(receiptPath);
        var receipt = JsonNode.Parse(receiptBytes)!.AsObject().Single().Value!;
        var steer = (string)receipt["native"]!["messageId"]!;
        JsonObject[] Read(string name) => File.ReadLines(Path.Combine(source, name + ".jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        var history = Read("restart-3-history");
        var suffix = Read("restart-3-suffix");
        Assert.AreEqual(2, history.Count(x => (string?)x["messageId"] == steer));
        var omitSteer = scenario == "omitted";
        var rekeyed = scenario == "rekeyed";
        var replay = history.Where(x => !omitSteer || (string?)x["messageId"] != steer).ToArray();
        if (rekeyed)
            foreach (var row in replay.Where(x => (string?)x["messageId"] == steer))
                row["messageId"] = "different-native-id";
        var calls = new ConcurrentQueue<string>();
        var fake = new ScriptedAdapter(scope.Adapter, async (transport, req, _) =>
        {
            calls.Enqueue(req.Method);
            if (req.Method == "initialize")
                return JsonNode.Parse("""
                    {"protocolVersion":2,"info":{"name":"recorded","version":"2"},"capabilities":{"session":{}},
                     "_meta":{"steering":{"supported":true},"gorynych/steeringMessageId":true}}
                    """);
            if (req.Method != "session/resume")
                throw new JsonRpcException(JsonRpcException.MethodNotFound, req.Method);
            Assert.AreEqual(root, (string?)req.Params?["sessionId"]);
            Assert.AreEqual("start", (string?)req.Params?["replayFrom"]?["type"]);
            foreach (var row in replay.Append(new JsonObject { ["sessionUpdate"] = "replay_complete" }).Concat(suffix))
                await transport.Rpc.SendNotificationAsync("session/update", new JsonObject
                {
                    ["sessionId"] = root, ["update"] = row.DeepClone()
                });
            return new JsonObject { ["sessionId"] = root };
        });

        var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true);
        var adapter = new V2Upstream(fake, ingress: ingress);
        var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
        Console.WriteLine($"Cold prefix copy {dir} scenario={scenario}");
        try
        {
            await using var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "cold-prefix", AcpV2 = true, Hosts = hosts,
                HostToken = InProcessHosts.Token
            }, [adapter]);
            hosts.Service = service;
            var feed = service.Feed(root);
            Assert.IsNull(service.Store.Get(root)!.HostSeen);
            Assert.IsNull(service.Store.Get(root)!.OtherHostSeen);
            Assert.IsEmpty(feed.Journal.ReadModel());
            Assert.IsFalse(File.Exists(Path.Combine(dir, "capture.db")));
            Assert.IsFalse(File.Exists(Path.Combine(dir, "native-capture.db")));
            await using var client = await ConnectAsync(service, 2, ct, agent: scope.Adapter);
            await client.Rpc.SendRequestAsync("session/resume", HybridRequest(root, record.Cwd!), ct);
            await feed.OpenGate.WaitAsync(ct);
            feed.OpenGate.Release();
            var native = ingress.ReadReplay(root)!;
            var rows = client.Rows.ToArray();
            File.WriteAllLines(Path.Combine(dir, "cold-client.jsonl"), rows.Select(x => x.ToJsonString()));
            Assert.AreEqual(1, rows.Count(x => (string?)x["sessionUpdate"] == "replay_complete"));
            Assert.AreEqual(omitSteer || rekeyed ? 0 : 1, feed.Journal.ReadSteerEvidence(scope, native.History).Count);
            var warm = Read("restart-3-client");
            CheckColdMessages(warm, replay, rows,
                feed.Journal.CaptureReplay().V1().OfType<JsonObject>().ToArray(), steer, omitSteer, rekeyed);
            var retained = feed.Journal.ReadScopedSteers(scope).Single().Value;
            Assert.AreEqual(SessionJournal.PromptReceiptState.Handed, retained.State);
            Assert.IsNull(retained.Consumption);
            Assert.AreEqual((string?)receipt["messageId"], retained.MessageId);
            Assert.IsNotNull(retained.Dispatch);
            var users = warm.Where(x => (string?)x["sessionUpdate"] == "user_message").ToArray();
            Assert.HasCount(5, users);
            Assert.AreEqual((string?)users[1]["messageId"], retained.MessageId);
            Assert.AreEqual(new NativeSteerId(scope.Adapter, root, steer), retained.Native);
            Assert.AreEqual((string?)users[0]["messageId"], retained.Dispatch.PromptMessageId);
            Assert.AreNotEqual(Guid.Empty, retained.Dispatch.ExecutionId);
            Assert.AreEqual((string?)receipt["dispatch"]?["promptId"], retained.Dispatch.PromptId);
        }
        finally { hosts.BreakAll(); }
        Console.WriteLine(string.Join(", ", calls));
        CollectionAssert.AreEqual(new[] { "initialize", "session/resume" }, calls.ToArray());
        CollectionAssert.AreEqual(receiptBytes, File.ReadAllBytes(receiptPath));
        CheckColdReceiptWindow(source, dir, root, receiptBytes);
    }

    // Characterize this stopped fixture. These differences describe current
    // reconstruction and should be revisited if a richer reader lands.
    static void CheckColdMessages(JsonObject[] original, JsonObject[] replay, JsonObject[] client,
        JsonObject[] journal, string steer, bool omitted, bool rekeyed)
    {
        static string? Kind(JsonObject x) => (string?)x["sessionUpdate"];
        static string Id(JsonObject x) => (string)x["messageId"]!;
        static (string Role, string Id, string Text)[] Transcript(JsonObject[] rows)
        {
            var result = new List<(string Role, string Id, string Text)>();
            foreach (var row in rows)
            {
                if (Kind(row) is "user_message" or "agent_message")
                {
                    Assert.AreEqual(0, row["content"]!.AsArray().Count);
                    result.Add((Kind(row)!, Id(row), ""));
                }
                if (Kind(row) is not ("user_message_chunk" or "agent_message_chunk")) continue;
                var last = result[^1];
                Assert.AreEqual(last.Role + "_chunk", Kind(row));
                Assert.AreEqual(last.Id, Id(row));
                Assert.AreEqual("text", (string?)row["content"]?["type"]);
                result[^1] = (last.Role, last.Id, last.Text + (string?)row["content"]?["text"]);
            }
            return result.ToArray();
        }

        var marker = Array.FindIndex(client, x => Kind(x) == "replay_complete");
        Assert.IsTrue(marker > 0);
        var actual = Transcript(client[..marker]);
        CollectionAssert.AreEqual(Transcript(replay), actual);
        var warm = Transcript(original);
        Assert.HasCount(10, warm);
        Assert.HasCount(omitted ? 9 : 10, actual);
        Assert.AreEqual(!omitted && !rekeyed, actual.Any(x => x.Id == steer));
        Assert.AreEqual(warm[^2].Text, warm[^4].Text);
        Assert.AreNotEqual(actual[^2].Id, actual[^4].Id);
        for (int i = 0; i < actual.Length; i++)
        {
            var before = warm[omitted && i >= 2 ? i + 1 : i];
            Assert.AreEqual(before.Role, actual[i].Role);
            Assert.AreEqual(before.Text, actual[i].Text);
            Assert.AreEqual(before.Role == "agent_message", before.Id == actual[i].Id);
        }
        var chunks = journal.Where(x => Kind(x) is "user_message_chunk" or "agent_message_chunk").ToArray();
        Assert.AreEqual(actual.Length, chunks.Length);
        for (int i = 0; i < chunks.Length; i++)
        {
            Assert.AreEqual(actual[i].Role + "_chunk", Kind(chunks[i]));
            Assert.AreEqual(actual[i].Id, Id(chunks[i]));
            Assert.AreEqual(actual[i].Text, (string?)chunks[i]["content"]?["text"]);
        }
        Assert.IsFalse(journal.Any(x => x["stopReason"] != null || x["_meta"]?["gorynych/steered"] != null));
        Assert.IsTrue(original.Any(x => (string?)x["status"] == "in_progress"));
        Assert.IsFalse(client.Any(x => (string?)x["status"] == "in_progress"));
        var tool = original.Single(x => (string?)x["status"] == "completed");
        var restored = client.Single(x => (string?)x["status"] == "completed");
        Assert.AreEqual((string?)tool["toolCallId"], (string?)restored["toolCallId"]);
        var terminal = (string)restored["content"]![0]!["terminalId"]!;
        var originalExit = original.Single(x => x["exitStatus"]?["exitCode"] != null);
        Assert.AreEqual(terminal, (string?)originalExit["terminalId"]);
        Assert.AreEqual(0, (int)originalExit["exitStatus"]!["exitCode"]!);
        var exit = client.Single(x => x["exitStatus"]?["exitCode"] != null);
        Assert.AreEqual(terminal, (string?)exit["terminalId"]);
        Assert.AreEqual(0, (int)exit["exitStatus"]!["exitCode"]!);
    }

    static void CheckColdReceiptWindow(string source, string coldDir, string root, byte[] receipts)
    {
        var item = JsonNode.Parse(receipts)!.AsObject().Single();
        var updated = DateTimeOffset.FromUnixTimeMilliseconds((long)item.Value!["updatedAt"]!);
        var deadline = updated + SessionJournal.PromptReceiptRetention;
        foreach (bool cold in new[] { false, true })
        {
            var file = SessionJournal.FileNameFor(root);
            var prior = Path.Combine(cold ? coldDir : source, "journal", file);
            var rows = File.ReadLines(prior).Select(x => JsonNode.Parse(x)!.AsObject()).ToArray();
            Assert.AreEqual(cold ? 0 : 4, rows.Count(x => (string?)x["stopReason"] == "end_turn"));
            Assert.AreEqual(cold ? 0 : 1, rows.Count(x => (bool?)x["_meta"]?["gorynych/steered"] == true));
            foreach (int delta in new[] { 0, 1 })
            {
                // Receipt lookup refreshes its timestamp. Use separate copies
                // for both sides of the boundary. Never dispatch a retry.
                var path = Path.Combine(TestDirs.New(), file);
                File.Copy(prior, path);
                File.WriteAllBytes(path + ".prompt-receipts.json", receipts);
                var result = new SessionJournal(path, 5000, true)
                    .ReservePromptReceipt(item.Key, deadline.AddMilliseconds(delta));
                Assert.AreEqual(!cold || delta == 0, result.Existing);
                if (result.Existing)
                {
                    Assert.AreEqual(SessionJournal.PromptReceiptState.Handed, result.State);
                    Assert.AreEqual((string?)item.Value["messageId"], result.MessageId);
                    Assert.IsNull(result.Consumption);
                }
                else Assert.AreEqual(SessionJournal.PromptReceiptState.Pending, result.State);
            }
        }
    }
}
