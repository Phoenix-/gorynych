using System.Text.Json.Nodes;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Previously recorded unkeyed prompts. Their original response IDs and
    // text exercise the predicate, without manufacturing mailbox receipts.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_RECORDED_CLAUDE_TURN")]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_CODEX_TURN")]
    public async Task NativeProcessMailboxEvidenceOnBothRecordedOpenings(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Requires an offline recording in " + variable);
            return;
        }
        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(path, "manifest.json")))!;
        Assert.AreEqual(name, (string?)manifest["agent"]);
        var root = (string)manifest["root"]!;
        var id = (string)manifest["id"]!;
        (string Address, JsonObject Update)[] Read(int pass) =>
            File.ReadLines(Path.Combine(path, $"source-{pass}.jsonl")).Select(line =>
            {
                var frame = JsonNode.Parse(line)!;
                return ((string)frame["sessionId"]!, frame["update"]!.AsObject());
            }).ToArray();

        var live = Read(0);
        var input = live.Single(row => row.Address == root && (string?)row.Update["messageId"] == id).Update;
        var body = input["content"]!;
        var text = (string)(body is JsonArray blocks ? blocks.Single()! : body)["text"]!;
        Assert.IsTrue(NativeMailboxEvidence.Matches(live, root, id, text, replay: false));
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        for (int pass = 1; pass <= 2; pass++)
        {
            // Validate both the upstream capture and what a new pair of
            // clients actually receives through the current service.
            var history = Read(pass);
            Assert.IsTrue(NativeMailboxEvidence.Matches(history, root, id, text, replay: true));
            var home = TestDirs.New();
            var replay = new RecordedReplay(variable, "tree", home, pass);
            Assert.AreEqual(root, replay.Root);
            File.WriteAllText(Path.Combine(home, "root.txt"), root);
            await using var lab = new ProcessLab(name, home, root) { Recording = replay.PathOnDisk };
            await lab.StartAsync("read", ct);
            await using (var ordinary = await lab.ClientAsync("read", true, ct))
            await using (var direct = await lab.ClientAsync("read", false, ct))
            {
                await Task.WhenAll(ordinary.Resume(root, ct), direct.Resume(root, ct));
                await lab.CheckHostAsync(direct, 1, ct);
                foreach (var reader in new[] { ordinary, direct })
                {
                    await LinkHarness.Until(() => replay.Current(reader), "current native state", 15000).WaitAsync(ct);
                    replay.Check(reader, name, reader == ordinary);
                    var rows = reader.Routed.ToArray();
                    Assert.IsTrue(NativeMailboxEvidence.Matches(rows, root, id, text, replay: true));
                    Assert.IsFalse(NativeMailboxEvidence.Matches(rows, root, id, text + " ", replay: true));
                    Assert.IsFalse(NativeMailboxEvidence.Matches(rows, root, id + "x", text, replay: true));
                }
                Console.WriteLine($"{name} pass={pass} rows={ordinary.Routed.Count}/{direct.Routed.Count} evidence={home}");
            }
            await lab.StopAsync(false);
            Assert.HasCount(1, lab.Calls("session/resume"));
            Assert.IsEmpty(lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls("session/new"));
            Assert.IsEmpty(lab.Calls("_session/steering"));
            lab.CheckDisk([text, .. replay.Sentinels()]);
        }
    }
}
