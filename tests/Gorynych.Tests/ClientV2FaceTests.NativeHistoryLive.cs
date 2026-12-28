using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use only an earlier isolated crash fixture. The catalog entry and locked
    // JSONL are copies. No creation, input, settings change or session delete.
    [TestMethod]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY", "GORYNYCH_TEST_CODEX_HISTORY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY", "GORYNYCH_TEST_CLAUDE_HISTORY")]
    public Task NativeHistoryLiveReadOnly(string name, string variable, string history) =>
        CheckNativeOpeningLive(name, variable, history, follow: false);

    [TestMethod]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY", "GORYNYCH_TEST_CODEX_HISTORY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY", "GORYNYCH_TEST_CLAUDE_HISTORY")]
    public Task NativeFollowLiveReadOnly(string name, string variable, string history) =>
        CheckNativeOpeningLive(name, variable, history, follow: true);

    static async Task CheckNativeOpeningLive(string name, string variable, string history, bool follow)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry ||
            Environment.GetEnvironmentVariable(history) is not { Length: > 0 } fixture)
        {
            Assert.Inconclusive($"Requires GORYNYCH_LIVE=1, {variable} and {history}.");
            return;
        }
        var identity = File.ReadAllLines(Path.Combine(fixture, "root.txt"));
        Assert.HasCount(3, identity);
        var root = identity[0];
        var cwd = identity[1];
        Assert.AreEqual(Path.GetFullPath(Path.Combine(fixture, "workspace")), Path.GetFullPath(cwd));
        Assert.AreEqual(name, identity[2]);
        var file = SessionJournal.FileNameFor(root);
        var original = File.ReadAllBytes(Path.Combine(fixture, "service-retained", "journal", file));
        var accepted = (string)JsonNode.Parse(File.ReadAllText(Path.Combine(fixture, "ack.json")))!["id"]!;
        static string[] UserIds(IEnumerable<JsonObject> rows) =>
            rows.Where(r => (string?)r["sessionUpdate"] == "user_message").Select(r => (string)r["messageId"]!).ToArray();
        List<JsonObject> Frames(string fileName) => File.ReadLines(Path.Combine(fixture, fileName))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToList();
        var previous = UserIds(Frames("first-retained.jsonl"));
        var retained = UserIds(Frames("source-retained.jsonl").SkipWhile(r => (string?)r["sessionUpdate"] != "replay_complete"));
        Assert.IsNotEmpty(retained);
        Console.WriteLine($"Prior acknowledgment present in old client={previous.Contains(accepted)}, native={retained.Contains(accepted)}.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        for (int pass = 0; pass < 2; pass++)
        {
            var dir = TestDirs.New();
            var journal = Path.Combine(dir, "journal", file);
            var ingress = new NativeIngress(4096, 8 << 20);
            var adapter = new LivePromptAdapter(name, entry, cwd, ingress);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            if (pass == 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
                File.WriteAllBytes(journal, original);
            }

            using (var locked = pass == 0 ? File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            await using (var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "native-history-live", AcpV2 = true, Hosts = hosts,
                HostToken = InProcessHosts.Token, NativeHistoryRootForTests = root, VerifyHostJournalForTests = true,
                FollowNativeHistoryForTests = follow,
            }, [adapter]))
            {
                hosts.Service = service;
                service.Store.Update(root, name, record => { record.Cwd = cwd; record.Draft = false; }, durable: true);
                if (follow)
                {
                    await using var a = await ConnectAsync(service, 2, ct, agent: name);
                    await using var b = await ConnectAsync(service, 2, ct, agent: name);
                    Task Open(V2Wire wire) => wire.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
                    await Task.WhenAll(Open(a), Open(b)).WaitAsync(ct);
                    var feed = service.Feed(root);
                    var link = service.Agent(name).RouteOf(root)!;
                    await LinkHarness.Until(() => feed.Clients().Length == 2 &&
                        feed.Clients().All(client => feed.HasNativeSubscription(client, link)), "both live readers").WaitAsync(ct);

                    // Compare the actual upstream ACP frames with both readers.
                    // Multiple partial information updates can describe one
                    // current value. Compare their effect on a client as well
                    // as every transcript patch, marker and current state.
                    var native = adapter.Native.ToArray();
                    Assert.IsTrue(native.All(f => f.SessionId == root && f.OwnerSessionId is null));
                    static string? Type(JsonObject row) => (string?)row["sessionUpdate"];
                    static bool Literal(JsonObject row) => Type(row) is not ("usage_update" or "cursor_update" or "session_info_update");
                    var expected = native.Select(f => f.Update).Where(Literal).ToArray();
                    static JsonObject ClientInfo(IEnumerable<JsonObject> rows)
                    {
                        var info = new JsonObject();
                        var metadata = new JsonObject { ["test/retained"] = true };
                        foreach (var row in rows.Where(row => Type(row) == "session_info_update"))
                        {
                            foreach (var field in row.Where(p => p.Key != "_meta")) info[field.Key] = field.Value?.DeepClone();
                            if (!row.TryGetPropertyValue("_meta", out var meta)) continue;
                            if (meta is null) metadata.Clear();
                            else foreach (var (key, value) in meta.AsObject())
                                if (value is null) metadata.Remove(key);
                                else metadata[key] = value.DeepClone();
                        }
                        info["_meta"] = metadata;
                        return info;
                    }
                    var info = ClientInfo(native.Select(f => f.Update));
                    static string Describe(IEnumerable<JsonObject> frames) => string.Join(" ", frames.Select(r =>
                        Type(r) + (Type(r) == "session_info_update" ? "[" + string.Join(",", r.Select(p => p.Key)) + "]" :
                            Type(r) == "state_update" ? "=" + (string?)r["state"] : "")));
                    Console.WriteLine($"source={Describe(native.Select(f => f.Update))}");
                    Console.WriteLine($"first={Describe(a.Rows)}");
                    Console.WriteLine($"client={Describe(b.Rows)}");
                    Assert.HasCount(1, expected.Where(r => Type(r) == "replay_complete"));
                    Assert.IsTrue(expected.Any(r => Type(r) == "state_update" && (string?)r["state"] == "idle"));
                    foreach (var reader in new[] { a, b })
                    {
                        var rows = reader.RoutedRows.ToArray();
                        Assert.IsTrue(rows.All(r => r.SessionId == root));
                        Assert.IsTrue(JsonNode.DeepEquals(info, ClientInfo(rows.Select(r => r.Update))), "Session metadata");
                        Assert.IsFalse(rows.TakeWhile(r => Type(r.Update) != "replay_complete")
                            .Any(r => Type(r.Update) is "session_info_update" or "usage_update" or "state_update"));
                        var actual = rows.Select(r => r.Update).Where(Literal).ToArray();
                        Assert.HasCount(expected.Length, actual);
                        for (var i = 0; i < actual.Length; i++)
                            Assert.IsTrue(JsonNode.DeepEquals(expected[i], actual[i]), $"Different native frame {i}");
                        CollectionAssert.AreEqual(retained, UserIds(actual));
                    }
                    Console.WriteLine($"{name} pass={pass} follow native={native.Length} a={a.Rows.Count} b={b.Rows.Count} " +
                        $"user={retained.Length} calls={string.Join(",", adapter.Calls)}");
                }
                else for (int reader = 1; reader <= 2; reader++)
                {
                    await using var wire = await ConnectAsync(service, 2, ct, agent: name);
                    int start = adapter.Native.Count;
                    try { await wire.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct); }
                    finally
                    {
                        var frames = adapter.Native.Skip(start).ToList();
                        Console.WriteLine($"{name} pass={pass} reader={reader} sent={string.Join(",", adapter.Calls)} " +
                            $"client={wire.Rows.Count} source={string.Join(",", frames.Select(f => f.Update["sessionUpdate"]))}");
                    }
                    var observed = adapter.Native.Skip(start).ToList();
                    Assert.IsTrue(observed.All(f => f.SessionId == root && f.OwnerSessionId is null));
                    var rows = observed.Select(f => f.Update).ToList();
                    static string? Kind(JsonObject row) => (string?)row["sessionUpdate"];
                    Assert.HasCount(1, rows.Where(row => Kind(row) == "replay_complete"));
                    var marker = rows.FindIndex(row => Kind(row) == "replay_complete");
                    // Usage may finish after the one-shot read, even during
                    // the next call. Keep all transcript frames and the state.
                    var expected = rows.Take(marker).Where(row => Kind(row) is not ("usage_update" or "cursor_update"))
                        .Concat(rows.Skip(marker)).ToList();
                    Assert.IsTrue(expected.Skip(wire.Rows.Count).All(row => Kind(row) == "usage_update"));
                    NativeHistoryCase.Exact(wire, expected.Take(wire.Rows.Count).ToList(), root);
                    CollectionAssert.AreEqual(retained, UserIds(wire.Rows));
                    Assert.IsTrue(wire.Rows.Any(row => Kind(row) == "state_update" && (string?)row["state"] == "idle"));
                    Assert.IsEmpty(service.Feed(root).Clients());
                }
                Assert.HasCount(follow ? 1 : 2, adapter.Calls.Where(method => method == "session/resume"));
                Assert.IsFalse(adapter.Calls.Any(method => method is not ("initialize" or "session/resume" or "session/close")));
                Assert.IsEmpty(adapter.Replies);
            }
            if (pass == 0) CollectionAssert.AreEqual(original, File.ReadAllBytes(journal));
            else Assert.IsFalse(File.Exists(journal));
            Assert.IsNull(new SessionStore(Path.Combine(dir, "gorynych.db")).Get(root)!.JournalCheckpoint);
        }
    }
}
