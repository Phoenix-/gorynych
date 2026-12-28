using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One new disposable session. Standalone manual opt-in, separate from
    // the unkeyed test. Never retry a key against a reopened native session.
    [TestMethod, TestCategory("Live"), DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public async Task NativeSessionKeysLive(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_NATIVE_KEYS") != name ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_NATIVE_KEYS={name} and {variable}.");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var cwd = TestDirs.New();
        var word = "river" + Guid.NewGuid().ToString("N")[..8];
        var text = $"Reply with only {word}. Do not use tools.";
        var keys = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };
        var accepted = new List<string>();
        var root = "";
        for (int pass = 0; pass <= 2; pass++)
        {
            string dir = TestDirs.New();
            var ingress = new NativeIngress(4096, 8 << 20);
            var inputs = new ConcurrentQueue<JsonObject>();
            var adapter = new LivePromptAdapter(name, Path.GetFullPath(entry), cwd, ingress, inputs);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            await using var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "native-keys-live", AcpV2 = true, WriteV2JournalRecords = pass != 1,
                Hosts = hosts, HostToken = InProcessHosts.Token, FollowNativeHistoryForTests = true,
                NativeNewAdapterForTests = pass == 0 ? name : null, NativeHistoryRootForTests = pass == 0 ? null : root,
                NativePromptKeysForTests = ingress,
            }, [adapter]);
            hosts.Service = service;
            await using var first = await ConnectAsync(service, 2, ct, agent: name);
            var wire = new Wire(service, "second reader");
            await using var second = await ConnectAsync(service, 2, ct, agent: name, wire: wire);
            V2Wire? replacement = null;
            Console.WriteLine($"{name} pass={pass} dir={dir} cwd={cwd}");
            try
            {
                if (pass == 0)
                {
                    var create = new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() };
                    if (name == "claude-acp") create["_meta"] = JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""");
                    var answer = await first.Rpc.SendRequestAsync("session/new", create, ct);
                    root = (string)answer!["sessionId"]!;
                    await Active(1);
                    var id = await NativeKeySend(first, keys[0], ct, text, root);
                    accepted.Add(id);
                    await Completed(1);
                    await Resume(second);
                    await Active(2);
                    Assert.AreEqual(id, await NativeKeySend(second, keys[0], ct, text, root));

                    var dropped = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    wire.HoldBackFromLink(line => JsonNode.Parse(line)?["result"]?["messageId"] is JsonValue receipt &&
                        receipt.TryGetValue<string>(out var value) && dropped.TrySetResult(value));
                    var pending = NativeKeySend(second, keys[1], ct, text, root);
                    if (await Task.WhenAny(dropped.Task, pending).WaitAsync(ct) == pending)
                        Assert.Fail($"Unexpected response at the client: {await pending}");
                    var lost = await dropped.Task.WaitAsync(ct);
                    Assert.AreNotEqual(id, lost);
                    accepted.Add(lost);
                    wire.Break();
                    await Assert.ThrowsAsync<IOException>(() => pending);
                    await Active(1);
                    await Completed(2);
                    Assert.AreEqual(3, inputs.Count, "A lost reply caused an automatic send.");
                    Assert.AreEqual(lost, await NativeKeySend(first, keys[1], ct, text, root));
                    replacement = await ConnectAsync(service, 2, ct, agent: name);
                    await Resume(replacement);
                    await Active(2);
                    await CloseReader(replacement);
                    Assert.AreEqual(2, first.Rows.Count(r => (string?)r["stopReason"] == "end_turn"));
                    Assert.AreEqual(4, inputs.Count);
                    for (int j = 0; j < inputs.Count; j++)
                        Assert.IsTrue(JsonNode.DeepEquals(Keyed(root, keys[j / 2], text), inputs.ElementAt(j)));
                }
                else
                {
                    service.Store.Update(root, name, r => { r.Cwd = cwd; r.Draft = false; }, durable: true);
                    await Task.WhenAll(Resume(first), Resume(second));
                    await Active(2);
                    foreach (var reader in new[] { first, second })
                        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => NativeKeySend(reader, keys[0], ct, text, root));
                    Assert.IsEmpty(inputs);
                }
                Assert.AreEqual(1, hosts.Launches);
                Assert.AreEqual(pass == 0 ? 1 : 0, adapter.Calls.Count(m => m == "session/new"));
                Assert.AreEqual(pass == 0 ? 4 : 0, adapter.Calls.Count(m => m == "session/prompt"));
                Assert.AreEqual(pass == 0 ? 0 : 1, adapter.Calls.Count(m => m == "session/resume"));
                Assert.DoesNotContain("_session/steering", adapter.Calls);
                var native = NativeMessages(adapter.Native.Where(n => n.SessionId == root).Select(n => n.Update), trim: false);
                CollectionAssert.AreEqual(new[] { ("user_message", text), ("agent_message", word),
                    ("user_message", text), ("agent_message", word) }, native.Select(m => (m.Kind, m.Kind == "agent_message" ? m.Text.Trim() : m.Text)).ToArray());
                CollectionAssert.AreEqual(accepted, native.Where(m => m.Kind == "user_message").Select(m => m.Id).ToArray());
                foreach (var reader in new[] { first, replacement ?? second })
                    CollectionAssert.AreEqual(native, NativeMessages(reader.Rows, trim: false));
                var journal = Path.Combine(dir, "journal", SessionJournal.FileNameFor(root));
                Assert.IsFalse(File.Exists(journal));
                Assert.IsFalse(File.Exists(journal + ".prompt-receipts.json"));
                Console.WriteLine($"Matched {native.Length} messages on both readers, {accepted.Count} accepted IDs.");
            }
            finally
            {
                Console.WriteLine($"Adapter calls {string.Join(",", adapter.Calls)}. Upstream updates " +
                    string.Join(",", adapter.Native.Select(n => (string?)n.Update["sessionUpdate"])));
                if (replacement is not null) await replacement.DisposeAsync();
            }

            Task Active(int count) => LinkHarness.Until(() => service.Agent(name).RouteOf(root) is { } route &&
                service.Feed(root).Clients().Length == count &&
                service.Feed(root).Clients().All(c => service.Feed(root).HasNativeSubscription(c, route)),
                "native subscriptions").WaitAsync(ct);

            Task Resume(V2Wire reader) => reader.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            Task CloseReader(V2Wire reader) => reader.Rpc.SendRequestAsync("session/close",
                new JsonObject { ["sessionId"] = root }, ct);

            async Task Completed(int count)
            {
                await LinkHarness.Until(() => first.Rpc.IsClosed ||
                    first.Rows.Count(r => r["stopReason"] is not null) >= count, "native turn finished", 90000).WaitAsync(ct);
                Assert.IsFalse(first.Rpc.IsClosed);
                Assert.AreEqual("end_turn", (string?)first.Rows.Last(r => r["stopReason"] is not null)["stopReason"]);
            }
        }
    }
}
