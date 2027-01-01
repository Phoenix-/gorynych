using System.Text;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Use real, persisted input for the entire opening. No injected history,
    // delayed terminal or modification of an existing harness conversation.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public async Task NativeProcessPilotBusyReconnectLive(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_BUSY_RECONNECT") != name ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_BUSY_RECONNECT={name} and {variable}.");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = limit.Token;
        entry = Path.GetFullPath(entry);
        var home = TestDirs.New();
        var cwd = Directory.CreateDirectory(Path.Combine(home, "workspace")).FullName;
        Console.WriteLine($"Busy reconnect {name} evidence={home}");
        string PathOf(string file) => Path.Combine(home, file);
        static string Word(string key) => key + Guid.NewGuid().ToString("N")[..10];
        var seed = Word("SEED");
        var code = Word("EDIT");
        var next = Word("BACK");
        // The host charges the JSON-encoded bytes. Each plus sign in the
        // fixture takes six bytes with the current encoder.
        var body = $"Isolated chat test. No tools or files. Ignore the line of plus signs and reply only with {seed}.\n" +
            new string('+', 90 * 1024) + $"\nReply only with {seed}.";
        var (root, original) = await ExternalTurn(name, entry, cwd, body, seed, ct);
        File.WriteAllLines(PathOf("root.txt"), [root, cwd, name, original, seed, code, next]);
        const string prompt = "Isolated chat test. No tools or files. Write twenty short phrases about mountains. " +
            "If you receive a correction, skip the rest and follow it immediately.";
        var edit = $"Correction. Stop the list. Write a short paragraph of about 100 words about the sea, " +
            $"then end with {code} alone on the last line. No tools or files.";
        var follow = $"Reply only with {next}. No tools or files.";
        await using var lab = new ProcessLab(name, home, root, NativeProcessTrace(home, entry, root))
        {
            PilotWriters = [root],
        };
        await lab.StartAsync(PilotMode, ct);
        string first, correction;
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            await Open(user, writable: true);
            await lab.CheckHostAsync(user, 1, ct);
            var baseline = NativeMessages(user.Rows, trim: false);
            Assert.IsTrue(baseline.Length == 2 && baseline[0] == ("user_message", original, body) &&
                baseline[1].Kind == "agent_message" && baseline[1].Text.Trim() == seed);
            var size = Source().TakeWhile(row => !Marker(row)).Sum(row => Encoding.UTF8.GetByteCount(row.ToJsonString()));
            Console.WriteLine($"root={root} openingBytes={size}");
            Assert.IsTrue(size > NativeIngress.PageBytes, "The real replay must exceed the shared opening.");
            first = await PilotSend(user, root, ct, prompt);
            await LinkHarness.Until(() => PilotRunning(user, root), "live foreground", 60000).WaitAsync(ct);
            var request = Prompt(edit, root);
            request["_meta"] = new JsonObject
            {
                ["steering"] = new JsonObject { ["idleBehavior"] = "promptRequired" },
                [GorynychProtocol.MetaPromptId] = Guid.NewGuid().ToString(),
            };
            var reply = await user.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, request, ct);
            Assert.AreEqual("injected", (string?)reply?["outcome"]);
            Assert.IsNull(reply?["_meta"]?[SteeringId]);
            var receipt = JsonNode.Parse(TestDirs.FakeInputLines(PathOf("steers.jsonl")).Single());
            Assert.AreEqual("injected", (string?)receipt?["outcome"]);
            correction = (string)receipt!["id"]!;
            Assert.IsFalse(string.IsNullOrWhiteSpace(correction));
            Assert.AreNotEqual(first, correction);
            await LinkHarness.Until(() => NativeMessages(user.Rows, trim: false).Contains(("user_message", correction, edit)),
                "native echo before restart", 30000).WaitAsync(ct);
            Assert.IsFalse(user.Rows.Any(TurnEnd), "The correction already finished before restart.");
            await lab.StopAsync(restart: true);
            await lab.CheckHostAsync(user, 1, ct);
            await LinkHarness.Until(() => (string?)user.Rows.LastOrDefault()?["state"] == "unknown",
                "lost opening on editor bridge", 15000).WaitAsync(ct);
            var stale = Snapshot(user, "stale");
            Assert.AreEqual("read-only", (string?)stale[^2]["_meta"]?[GorynychProtocol.MetaInteractivity]);
            Assert.AreEqual("unknown", (string?)stale[^1]["state"]);
            Assert.IsFalse(stale[^1].ContainsKey("stopReason") || stale[^1].ContainsKey("background"));
            Assert.IsFalse(stale.Any(TurnEnd));
            Assert.AreEqual(1, await NativeHostTurns(user, ct), "The actual host must still be busy.");
            var live = Source();
            Assert.IsFalse(live.Any(TurnEnd), "The adapter had already finished.");
            Console.WriteLine($"first={first} steer={correction} busyThrough={live.Length}");
            File.WriteAllText(PathOf("busy-through.txt"), live.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.HasCount(1, lab.Calls("session/resume"));
        }

        (string Kind, string Id, string Text)[] completed;
        await using (var fresh = await lab.ClientAsync(PilotMode, true, ct))
        {
            await lab.CheckHostAsync(fresh, 1, ct);
            while (await NativeHostTurns(fresh, ct) != 0) await Task.Delay(100, ct);
            await Open(fresh, writable: true);
            var replay = NativeMessages(Snapshot(fresh, "reload"), trim: false);
            Assert.IsTrue(replay.Where(m => m.Kind == "user_message").SequenceEqual(
                [("user_message", original, body), ("user_message", first, prompt), ("user_message", correction, edit)]));
            Assert.IsTrue(replay[^1].Kind == "agent_message" && replay[^1].Text.TrimEnd().EndsWith(code, StringComparison.Ordinal));
            var offset = fresh.Routed.Count;
            var last = await PilotSend(fresh, root, ct, follow);
            await LinkHarness.Until(() => fresh.Rows.Skip(offset).Any(TurnEnd), "continued after reload", 90000).WaitAsync(ct);
            completed = NativeMessages(Snapshot(fresh, "continued"), trim: false);
            Assert.IsTrue(completed.Length == replay.Length + 2 && completed.Take(replay.Length).SequenceEqual(replay));
            Assert.AreEqual(("user_message", last, follow), completed[^2]);
            Assert.AreEqual("agent_message", completed[^1].Kind);
            Assert.AreEqual(next, completed[^1].Text.Trim());
        }
        await lab.StopReattachedAsync();
        lab.CheckDisk(seed, code, next);
        await using var cold = new ProcessLab(name, home, root, NativeProcessTrace(home, entry, root))
        {
            PilotViewers = [root],
        };
        await cold.StartAsync(PilotMode, ct);
        await using (var reader = await cold.ClientAsync(PilotMode, true, ct))
        {
            await Open(reader, writable: false);
            Assert.IsTrue(completed.SequenceEqual(NativeMessages(Snapshot(reader, "cold"), trim: false)),
                "Fresh host changed the ordered message IDs or text.");
        }
        await cold.StopAsync(false);
        Assert.HasCount(3, cold.Calls("session/resume"));
        Assert.HasCount(2, cold.Calls("session/prompt"));
        Assert.HasCount(1, cold.Calls(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(cold.Calls("session/new"));
        Assert.IsEmpty(cold.Calls("session/cancel"));
        cold.CheckDisk(seed, code, next);

        static bool Marker(JsonObject row) => (string?)row["sessionUpdate"] == "replay_complete";
        JsonObject[] Source() => TestDirs.FakeInputLines(PathOf("source.jsonl")).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();

        async Task Open(ProcessReader reader, bool writable)
        {
            var result = await reader.Rpc.SendRequestAsync("session/resume", NativeHistoryCase.Request(root), ct);
            Assert.AreEqual(writable, result?["_meta"]?[GorynychProtocol.MetaSessionSteering]?.GetValue<bool>() == true);
            await LinkHarness.Until(() => reader.Rows.LastOrDefault(r => (string?)r["sessionUpdate"] == "state_update")
                is { } state && (string?)state["state"] == "idle" && state["background"] is JsonArray { Count: 0 },
                "current idle with no background", 30000).WaitAsync(ct);
            Assert.AreEqual(1, reader.Rows.Count(Marker));
        }

        JsonObject[] Snapshot(ProcessReader reader, string phase)
        {
            var rows = reader.Routed.ToArray();
            Assert.IsTrue(rows.All(r => r.Address == root));
            File.WriteAllLines(PathOf(phase + ".jsonl"), rows.Select(r => r.Update.ToJsonString()));
            return rows.Select(r => r.Update).ToArray();
        }
    }
}
