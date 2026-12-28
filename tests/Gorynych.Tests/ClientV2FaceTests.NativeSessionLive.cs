using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One new root in a disposable host, two senders, then two fresh
    // conductor/host pairs with just the adapter address and working folder.
    [TestMethod]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public async Task NativeIntegratedPromptLive(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_NATIVE_SESSION") != "1" ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_NATIVE_SESSION=1 and {variable}.");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var cwd = TestDirs.New();
        var word = "river" + Guid.NewGuid().ToString("N")[..8];
        var text = $"Reply with only {word}. Do not use tools.";
        var ids = new List<string>();
        var root = "";
        for (var pass = 0; pass <= 2; pass++)
        {
            var dir = TestDirs.New();
            var ingress = new NativeIngress(4096, 8 << 20);
            var adapter = new LivePromptAdapter(name, Path.GetFullPath(entry), cwd, ingress);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            await using var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "native-prompt-live", AcpV2 = true, WriteV2JournalRecords = pass != 1,
                Hosts = hosts, HostToken = InProcessHosts.Token, FollowNativeHistoryForTests = true,
                NativeNewAdapterForTests = pass == 0 ? name : null, NativeHistoryRootForTests = pass == 0 ? null : root,
            }, [adapter]);
            hosts.Service = service;
            await using var first = await ConnectAsync(service, 2, ct, agent: name);
            await using var second = await ConnectAsync(service, 2, ct, agent: name);
            Console.WriteLine($"{name} pass={pass} dir={dir} cwd={cwd}");
            try
            {
                if (pass == 0)
                {
                    var create = new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() };
                    if (name == "claude-acp") create["_meta"] = JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""");
                    var answer = await first.Rpc.SendRequestAsync("session/new", create, ct);
                    root = (string)answer!["sessionId"]!;
                    await Send(first, 1);
                    await Resume(second);
                    await Send(second, 2);
                }
                else
                {
                    service.Store.Update(root, name, r => { r.Cwd = cwd; r.Draft = false; }, durable: true);
                    await Task.WhenAll(Resume(first), Resume(second));
                }

                Assert.AreEqual(1, hosts.Launches);
                Assert.AreEqual(pass == 0 ? 1 : 0, adapter.Calls.Count(m => m == "session/new"));
                Assert.AreEqual(pass == 0 ? 2 : 0, adapter.Calls.Count(m => m == "session/prompt"));
                Assert.AreEqual(pass == 0 ? 0 : 1, adapter.Calls.Count(m => m == "session/resume"));
                Assert.DoesNotContain("_session/steering", adapter.Calls);
                var source = adapter.Native.Where(n => n.SessionId == root).Select(n => n.Update).ToArray();
                var expected = new[] { ("user_message", text), ("agent_message", word),
                    ("user_message", text), ("agent_message", word) };
                var native = Messages(source);
                CollectionAssert.AreEqual(expected, native.Select(m => (m.Kind, m.Text)).ToArray());
                CollectionAssert.AreEqual(ids, native.Where(m => m.Kind == "user_message").Select(m => m.Id).ToArray());
                foreach (var reader in new[] { first, second })
                {
                    CollectionAssert.AreEqual(native, Messages(reader.Rows));
                    Assert.AreEqual(reader == first && pass == 0 ? 0 : 1,
                        reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                }
                Assert.IsFalse(File.Exists(Path.Combine(dir, "journal", SessionJournal.FileNameFor(root))));
                Console.WriteLine($"Matched {native.Length} native messages and {ids.Count} accepted IDs for both clients.");
            }
            finally
            {
                Console.WriteLine($"Calls {string.Join(",", adapter.Calls)}. Native rows " +
                    string.Join(",", adapter.Native.Select(n => (string?)n.Update["sessionUpdate"])));
            }

            Task Resume(V2Wire wire) => wire.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);

            async Task Send(V2Wire sender, int readers)
            {
                var feed = service.Feed(root);
                await LinkHarness.Until(() => service.Agent(name).RouteOf(root) is { } route && feed.Clients().Length == readers &&
                    feed.Clients().All(c => feed.HasNativeSubscription(c, route)), "native subscriptions").WaitAsync(ct);
                var offset = first.Rows.Count;
                var other = second.Rows.Count;
                var reply = await sender.Rpc.SendRequestAsync("session/prompt", Prompt(text, root), ct);
                var id = (string)reply!["messageId"]!;
                Assert.IsFalse(string.IsNullOrWhiteSpace(id));
                Assert.DoesNotContain(id, ids);
                ids.Add(id);
                // The observer records the binding at idle. The sender
                // already has the adapter's ID as soon as it was inserted.
                await LinkHarness.Until(() => first.Rpc.IsClosed || second.Rpc.IsClosed ||
                    Terminal(first, offset) is not null && (readers == 1 || Terminal(second, other) is not null),
                    "native turn finished on every client", 90000).WaitAsync(ct);
                Verify(first, offset);
                if (readers == 2) Verify(second, other);
                await LinkHarness.Until(() => adapter.Replies.Count == readers, "native binding at idle").WaitAsync(ct);
                var binding = adapter.Replies.Last();
                Assert.AreEqual(id, binding.NativeMessageId);
                Assert.IsNull(binding.ServiceMessageId);

                static JsonObject? Terminal(V2Wire reader, int from) => reader.Rows.Skip(from)
                    .FirstOrDefault(r => (string?)r["state"] == "idle" && r["stopReason"] is not null);

                static void Verify(V2Wire reader, int from)
                {
                    Assert.IsFalse(reader.Rpc.IsClosed, "The native subscription was lost.");
                    var terminal = Terminal(reader, from)!;
                    Assert.AreEqual("end_turn", (string?)terminal["stopReason"], terminal.ToJsonString());
                }
            }
        }

        // Independent text reduction. Headers replace content, chunks append.
        static (string Kind, string Id, string Text)[] Messages(IEnumerable<JsonObject> rows)
        {
            var messages = new Dictionary<(string Kind, string Id), string>();
            foreach (var row in rows)
            {
                var kind = (string)row["sessionUpdate"]!;
                if (kind is not ("user_message" or "agent_message" or "user_message_chunk" or "agent_message_chunk")) continue;
                var id = (string)row["messageId"]!;
                if (kind.EndsWith("_chunk", StringComparison.Ordinal))
                {
                    var key = (kind[..^6], id);
                    messages[key] = messages.GetValueOrDefault(key, "") + (string)row["content"]!["text"]!;
                }
                else if (row.TryGetPropertyValue("content", out var body))
                    messages[(kind, id)] = body is JsonArray blocks
                        ? string.Concat(blocks.Select(block => (string)block!["text"]!)) : "";
            }
            return messages.Select(kv => (kv.Key.Kind, kv.Key.Id, kv.Value.Trim())).ToArray();
        }
    }
}
