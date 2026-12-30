using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use only the adapter's updates, never a saved declaration, prompt or
    // session ID. The two new test addresses share one isolated adapter.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_PEER_PAIR")]
    [DataRow("codex-acp", "GORYNYCH_RECORDED_PEER_CODEX")]
    [DataRow("claude-acp", "GORYNYCH_RECORDED_PEER_CLAUDE")]
    public async Task NativeProcessRecordedPeerOpenings(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } paths)
        {
            Assert.Inconclusive("Requires the resumed peer recording directories in " + variable);
            return;
        }
        var directories = paths.Split(Path.PathSeparator);
        bool paired = variable == "GORYNYCH_RECORDED_PEER_PAIR";
        Assert.HasCount(paired ? 1 : 2, directories);
        Assert.IsTrue(directories.All(Path.IsPathFullyQualified));
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string[] roots = [sample.First, sample.Second];
        var offers = roots.Select(_ => new NativePeerCoordinator.Offer(ToolPipe())).ToArray();
        lab.PeerPins = roots.Select((root, i) => offers[i].Pin(name, root)).ToArray();
        var openings = roots.Select((_, i) => ReadOpenings(directories[paired ? 0 : i], i)).ToArray();
        File.WriteAllText(Path.Combine(sample.Home, "steering"), "chunk");
        await lab.StartAsync(PilotMode, ct);
        await using (var editor = await lab.ClientAsync(PilotMode, true, ct))
        {
            for (int i = 0; i < roots.Length; i++)
            {
                var root = roots[i];
                Replay(i, 0);
                await editor.Resume(root, ct);
                Compare(editor, i, 0);
                Replay(i, 1);
                await using (var owner = await lab.ClientAsync(PilotMode, false, ct))
                {
                    await Bind(owner, root, offers[i], ct);
                    Compare(owner, i, 1);
                    await DiscoveryClose(owner, root, ct);
                }
                Replay(i, 2);
                await using var release = await lab.ClientAsync(PilotMode, false, ct);
                await release.Resume(root, ct);
                Compare(release, i, 2);
                // The editor received only one history, plus state changes
                // from the two later openings. There was no live prompt.
                Compare(editor, i, 0);
            }
            await lab.CheckHostAsync(editor, 1, ct);
        }
        await lab.StopAsync(false);
        lab.PeerPins = [];
        await lab.StartAsync(PilotMode, ct);
        await using (var reader = await lab.ClientAsync(PilotMode, false, ct))
        await using (var bridge = await lab.ClientAsync(PilotMode, true, ct))
        {
            for (int i = roots.Length - 1; i >= 0; i--)
            {
                Replay(i, 3);
                await Task.WhenAll(reader.Resume(roots[i], ct), bridge.Resume(roots[i], ct));
                Compare(reader, i, 3);
                Compare(bridge, i, 3);
                CollectionAssert.AreEqual(new[] { "", offers[i].Server, "", "" }, OpenServers(lab, roots[i]));
            }
            // One current host, two distinct host IDs across the cold restart.
            await lab.CheckHostAsync(reader, 2, ct);
        }
        await lab.StopAsync(false);
        foreach (var method in new[] { "session/new", "session/prompt", GorynychProtocol.MethodSteering, "session/cancel" })
            Assert.IsEmpty(lab.Calls(method));
        lab.CheckDisk(offers[0].Token, offers[1].Token);

        void Replay(int i, int pass) => File.WriteAllLines(Path.Combine(sample.Home, "peer-opening.jsonl"),
            openings[i][pass].Select(row => row.ToJsonString()));

        void Compare(ProcessReader client, int i, int pass)
        {
            var actual = client.Routed.Where(r => r.Address == roots[i]).Select(r => r.Update).ToArray();
            Assert.AreEqual(1, actual.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            var expected = openings[i][pass];
            CollectionAssert.AreEqual(NativeMessages(expected, trim: false), NativeMessages(actual, trim: false));
            var tools = expected.Where(Tool).ToArray();
            var shown = actual.Where(Tool).ToArray();
            Assert.AreEqual(pass >= 2, tools.Length != 0);
            Assert.HasCount(tools.Length, shown);
            for (int n = 0; n < tools.Length; n++)
            {
                var patch = tools[n].DeepClone().AsObject();
                if (patch.Remove("capabilities", out var controls)) Assert.IsNull(controls);
                Assert.IsTrue(JsonNode.DeepEquals(patch, shown[n]), $"Changed tool {n} on pass {pass}.");
            }

            static bool Tool(JsonObject row) => (string?)row["sessionUpdate"] == "tool_call_update";
        }

        JsonObject[][] ReadOpenings(string directory, int index)
        {
            JsonObject[] Read(string file) => File.ReadLines(Path.Combine(directory, file + ".jsonl"))
                .Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
            var replies = Read("opens");
            if (paired)
            {
                var recipient = (string)Read("steers").Single()["sessionId"]!;
                replies = replies.Where(r => ((string?)r["sessionId"] == recipient) == (index == 1)).ToArray();
            }
            Assert.HasCount(4, replies);
            Assert.IsTrue(replies.All(r => r["error"] is null));
            var rows = Read(paired && index == 1 ? "second-source" : "source");
            // Each history starts with the same earlier user ID. Leave
            // late usage notifications between the openings out of replay.
            var first = (string)rows[0]["messageId"]!;
            var starts = Enumerable.Range(0, rows.Length).Where(n =>
                (string?)rows[n]["sessionUpdate"] == "user_message" && (string?)rows[n]["messageId"] == first).ToArray();
            Assert.HasCount(4, starts);
            return replies.Select((receipt, n) =>
            {
                int end = (int)receipt["through"]! + (n == 3 ? starts[n] : 0);
                Assert.IsTrue(end > starts[n] && end <= (n == 3 ? rows.Length : starts[n + 1]));
                var opening = rows[starts[n]..end];
                Assert.AreEqual(1, opening.Count(row => (string?)row["sessionUpdate"] == "replay_complete"));
                var idle = opening.Last(row => (string?)row["sessionUpdate"] == "state_update");
                Assert.AreEqual("idle", (string?)idle["state"]);
                Assert.IsTrue(idle["background"] is JsonArray { Count: 0 });
                return opening;
            }).ToArray();
        }
    }
}
