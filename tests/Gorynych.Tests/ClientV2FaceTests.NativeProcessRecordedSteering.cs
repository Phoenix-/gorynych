using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One user correction, the idle sender of a letter and the running
    // recipient. Only the recorded root updates go to a scripted adapter.
    // It has three new addresses and never executes the recorded tools.
    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", "GORYNYCH_RECORDED_CLAUDE_STEERING")]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_CODEX_STEERING")]
    public async Task NativeProcessRecordedSteeringOverTwoBridges(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } paths)
        {
            Assert.Inconclusive("Requires the user, sender and recipient recording directories in " + variable);
            return;
        }
        var directories = paths.Split(Path.PathSeparator);
        Assert.HasCount(3, directories);
        Assert.IsTrue(directories.All(Path.IsPathFullyQualified));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string[] tabs = [sample.First, sample.Second, sample.Watch];
        var expected = new Dictionary<string, List<JsonObject>>();
        using (var history = File.CreateText(Path.Combine(sample.Home, "pilot-events.jsonl")))
        {
            foreach (var (root, directory) in tabs.Zip(directories))
                expected.Add(root, CopyReplay(root, directory, history));
        }

        var service = await lab.StartAsync(PilotMode, ct);
        await using (var a = await lab.ClientAsync(PilotMode, true, ct))
        await using (var b = await lab.ClientAsync(PilotMode, true, ct))
        {
            foreach (var tab in tabs) await a.Resume(tab, ct);
            await Verify(a, 1);
            foreach (var tab in tabs.Reverse()) await b.Resume(tab, ct);
            await Verify(b, 1);
            await lab.CheckHostAsync(a, 1, ct);
            Assert.HasCount(3, lab.Calls("session/resume"));

            await lab.StopAsync(restart: true);
            await Task.WhenAll(Verify(a, 2), Verify(b, 2));
            await lab.CheckHostAsync(b, 1, ct);
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(1, lab.Calls("initialize"));
        CollectionAssert.AreEquivalent(tabs.Concat(tabs).ToArray(),
            lab.Calls("session/resume").Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        foreach (var method in new[] { "session/new", "session/prompt", GorynychProtocol.MethodSteering, "session/cancel" })
            Assert.IsEmpty(lab.Calls(method), method);
        lab.CheckDisk(expected.Values.SelectMany(rows => NativeMessages(rows)).Select(m => m.Id).ToArray());

        async Task Verify(ProcessReader reader, int pass)
        {
            await LinkHarness.Until(() => reader.Rpc.IsClosed || tabs.All(tab =>
                reader.Routed.Count(r => r.Address == tab && (string?)r.Update["state"] == "idle") >= pass),
                "three recorded histories", 30000).WaitAsync(ct);
            Assert.IsFalse(reader.Rpc.IsClosed);
            var status = await reader.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.AreEqual(pass == 1, service == (int)status!["processId"]!);
            Assert.IsTrue(reader.Routed.All(r => expected.ContainsKey(r.Address)));
            foreach (var (tab, rows) in expected)
            {
                var updates = reader.Routed.Where(r => r.Address == tab).Select(r => r.Update).ToArray();
                // The bridge consumes the recovery marker itself.
                Assert.AreEqual(1, updates.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
                Assert.AreEqual(rows.Count, Array.FindIndex(updates, r => (string?)r["sessionUpdate"] == "replay_complete"));
                var patches = updates.Where(r => (string?)r["sessionUpdate"] is not
                    ("state_update" or "session_info_update" or "replay_complete")).ToArray();
                Assert.HasCount(rows.Count * pass, patches);
                for (int i = 0; i < patches.Length; i++)
                    Assert.IsTrue(JsonNode.DeepEquals(rows[i % rows.Count], patches[i]),
                        $"Changed recorded message or tool at patch {i} on pass {pass}.");
            }
        }

        List<JsonObject> CopyReplay(string root, string directory, TextWriter history)
        {
            JsonObject[] Read(string file) => File.ReadLines(Path.Combine(directory, file + ".jsonl"))
                .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
            var source = Read("source");
            var end = Array.FindLastIndex(source, TurnEnd);
            var marker = Array.FindIndex(source, r => (string?)r["sessionUpdate"] == "replay_complete");
            Assert.IsTrue(end >= 0 && marker > end && marker == Array.FindLastIndex(source,
                r => (string?)r["sessionUpdate"] == "replay_complete"));
            var cold = source[(end + 1)..marker];
            var messages = NativeMessages(cold, trim: false);
            CollectionAssert.AreEqual(NativeMessages(source[..(end + 1)], trim: false), messages);
            var ids = Read("acks").Select(r => (string)r["messageId"]!).ToList();
            if (root != sample.Second)
            {
                var receipt = Read("steers").Single();
                Assert.AreEqual("injected", (string?)receipt["outcome"]);
                ids.Add((string)receipt["id"]!);
            }
            Assert.HasCount(2, ids);
            Assert.AreNotEqual(ids[0], ids[1]);
            CollectionAssert.AreEqual(ids.ToArray(), messages.Where(m => m.Kind == "user_message").Select(m => m.Id).ToArray());
            Assert.AreEqual(root != sample.First, cold.Any(r => (string?)r["sessionUpdate"] == "tool_call_update"));

            var visible = new List<JsonObject>();
            foreach (var row in cold)
            {
                var kind = (string)row["sessionUpdate"]!;
                history.WriteLine(new JsonObject { ["sessionId"] = root, ["update"] = row.DeepClone() }.ToJsonString());
                if (kind == "cursor_update") continue;
                // This face does not offer upstream tool controls. Keep every
                // other field, including opaque arguments and results.
                if (kind == "tool_call_update" && row.Remove("capabilities", out var controls)) Assert.IsNull(controls);
                visible.Add(row);
            }
            Console.WriteLine($"Recorded steering replay: {messages.Length} messages, {visible.Count} patches.");
            return visible;
        }
    }
}
