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
    public async Task NativeHistoryLiveReadOnly(string name, string variable, string history)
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
            }, [adapter]))
            {
                hosts.Service = service;
                service.Store.Update(root, name, record => { record.Cwd = cwd; record.Draft = false; }, durable: true);
                for (int reader = 1; reader <= 2; reader++)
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
                Assert.HasCount(2, adapter.Calls.Where(method => method == "session/resume"));
                Assert.IsFalse(adapter.Calls.Any(method => method is not ("initialize" or "session/resume" or "session/close")));
                Assert.IsEmpty(adapter.Replies);
            }
            if (pass == 0) CollectionAssert.AreEqual(original, File.ReadAllBytes(journal));
            else Assert.IsFalse(File.Exists(journal));
            Assert.IsNull(new SessionStore(Path.Combine(dir, "gorynych.db")).Get(root)!.JournalCheckpoint);
        }
    }
}
