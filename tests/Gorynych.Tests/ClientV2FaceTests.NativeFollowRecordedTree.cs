using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // These are captured RPC notifications with their original addresses and
    // reply position. The ingress copy supplies independent scope and history.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_RECORDED_CLAUDE_TREE")]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_CODEX_TREE")]
    public async Task NativeFollowRecordedTree(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } path)
        {
            Assert.Inconclusive("Requires a stopped v2 tree recording in " + variable);
            return;
        }

        JsonObject[] Read(string file) => File.ReadLines(Path.Combine(path, file))
            .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        var wire = Read("wire-1.jsonl");
        var expected = Read("source-1.jsonl");
        var boundary = Array.FindIndex(wire, row => row.ContainsKey("reply"));
        Assert.IsGreaterThan(0, boundary);
        var root = (string)wire[0]["sessionId"]!;
        var child = expected.Select(row => (string)row["sessionId"]!).Where(id => id != root).Distinct().Single();
        var before = wire.Take(boundary)
            .Select(row => RecordingFrame((string)row["sessionId"]!, row["update"]!.DeepClone().AsObject())).ToArray();
        var after = wire.Skip(boundary + 1).ToArray();
        var (service, adapter, journal) = RecordedService(name, root, before);
        await using var release = service;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        await using var first = await ConnectAsync(service, 2, ct, agent: name);
        await using var second = await ConnectAsync(service, 2, ct, agent: name);
        await first.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
        Assert.AreEqual(expected.Length - after.Length, first.RoutedRows.Count);
        foreach (var item in after)
            await SendRecordedUpdate(adapter, (string)item["sessionId"]!, item["update"]!.AsObject());
        await LinkHarness.Until(() => first.RoutedRows.Count >= expected.Length, "recorded post-reply rows").WaitAsync(ct);
        await second.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);

        // Use the frozen pre-projection copy, including all message links.
        // Never print private payloads in a failed assertion or log.
        var reference = expected.Select(row =>
        {
            var id = (string)row["sessionId"]!;
            Assert.IsTrue(id == root ? row["owner"] is null : (string?)row["owner"] == root);
            var update = row["update"]!.DeepClone().AsObject();
            if ((string?)update["sessionUpdate"] is "tool_call_update" or "subagent_update" or "terminal_update")
                update.Remove("capabilities");
            if ((bool)row["history"]! && (string?)update["sessionUpdate"] == "subagent_update") update.Remove("state");
            return (Id: id, Update: update);
        }).ToArray();
        var initial = first.RoutedRows.ToArray();
        Assert.AreEqual(reference.Length, initial.Length);
        for (int i = 0; i < reference.Length; i++)
            Assert.IsTrue(reference[i].Id == initial[i].SessionId && JsonNode.DeepEquals(reference[i].Update, initial[i].Update),
                $"Different initial frame at {i}.");
        foreach (var id in new[] { root, child })
        {
            var original = reference.Where(row => row.Id == id).Select(row => row.Update).ToArray();
            var joined = second.RoutedRows.Where(row => row.SessionId == id).Select(row => row.Update).ToArray();
            var history = Array.FindIndex(original, r => (string?)r["sessionUpdate"] == "replay_complete");
            Assert.IsGreaterThan(0, history);
            Assert.AreEqual(1, joined.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            Assert.IsGreaterThan(history, joined.Length);
            for (int i = 0; i <= history; i++)
                Assert.IsTrue(JsonNode.DeepEquals(original[i], joined[i]), $"Different replay patch at {i}.");
            foreach (var kind in new[] { "state_update", "subagent_update", "config_option_update", "usage_update" })
            {
                JsonObject? Last(JsonObject[] rows) => rows.Skip(history + 1).LastOrDefault(r => (string?)r["sessionUpdate"] == kind);
                Assert.IsTrue(JsonNode.DeepEquals(Last(original), Last(joined)), $"Different current {kind}.");
            }
        }
        Assert.IsFalse(second.RoutedRows.Any(row => row.SessionId != root && row.SessionId != child));
        await VerifyRecordedContinuation(adapter, first, second, root, ct);
        CollectionAssert.AreEqual(new[] { "initialize", "session/resume" }, adapter.Calls.ToArray());
        var childJournal = Path.Combine(Path.GetDirectoryName(journal)!, SessionJournal.FileNameFor(child));
        Assert.IsFalse(File.Exists(journal));
        Assert.IsFalse(File.Exists(childJournal));
        Assert.IsNull(service.Store.Get(child));
    }

    static async Task SendRecordedUpdate(FollowRecording adapter, string target, JsonObject row) =>
        await adapter.Source!.SendNotificationAsync("session/update", new JsonObject
        {
            ["sessionId"] = target, ["update"] = row.DeepClone(),
        });
}
