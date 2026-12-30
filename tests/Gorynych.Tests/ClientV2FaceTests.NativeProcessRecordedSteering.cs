using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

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
        await RecoverPilotBridgesAsync(name, crash: false, directories);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", true)]
    public Task NativeProcessPilotBridgesShareOneRestart(string name, bool crash) =>
        RecoverPilotBridgesAsync(name, crash);

    [TestMethod, DoNotParallelize]
    [DataRow("claude-acp", false)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", true)]
    public async Task NativeProcessPilotBridgesShareOneColdLaunch(string name, bool withdrawn)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        lab.ExpectBridgeLaunch();
        // An earlier bridge may leave before spawning the service. Neither
        // waiter may start it until that launch claim is gone.
        var prior = withdrawn ? AcpBridge.TryClaimPilotLaunch(lab.Pipe, lab.Data) : null;
        if (withdrawn) Assert.IsNotNull(prior);
        var clients = new[] { lab.ClientAsync(PilotMode, true, ct), lab.ClientAsync(PilotMode, true, ct) };
        Task<string> first, second;
        try
        {
            bool waited = true;
            using (prior)
            {
                if (prior is not null)
                {
                    await using var early = await ServicePipe.ConnectAsync(lab.Pipe, TimeSpan.FromSeconds(2), ct);
                    waited = early is null && clients.All(c => !c.IsCompleted);
                }
            }
            var readers = await Task.WhenAll(clients);
            Assert.IsTrue(waited, "A waiting bridge launched while another bridge held the claim.");
            first = readers[0].BridgeErrors!;
            second = readers[1].BridgeErrors!;
            foreach (var reader in readers)
            {
                await reader.Resume(sample.First, ct);
                await lab.CheckHostAsync(reader, 1, ct);
            }
            var stats = await Task.WhenAll(readers.Select(r =>
                r.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct)));
            Assert.AreEqual((int)stats[0]!["processId"]!, (int)stats[1]!["processId"]!);
        }
        finally
        {
            foreach (var client in clients)
            {
                await ((Task)client).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (client.IsCompletedSuccessfully) await (await client).DisposeAsync();
            }
        }
        await lab.StopReattachedAsync();
        await CheckSingleLaunchAsync(lab, first, second, ct);
        Assert.HasCount(1, lab.Calls("initialize"));
        Assert.HasCount(1, lab.Calls("session/resume"));
        foreach (var method in new[] { "session/new", "session/prompt", GorynychProtocol.MethodSteering, "session/cancel" })
            Assert.IsEmpty(lab.Calls(method), method);
        lab.CheckDisk();
    }

    static async Task CheckSingleLaunchAsync(ProcessLab lab, Task<string> first, Task<string> second, CancellationToken ct)
    {
        // Both bridges can reconnect to the winner while a second service
        // waits for the same instance lock. It must not take over on shutdown.
        var starts = (await Task.WhenAll(first, second)).SelectMany(s => s.Split('\n'))
            .Count(line => line.StartsWith("gorynych acp: starting the service ", StringComparison.Ordinal));
        var extra = await ServicePipe.ConnectAsync(lab.Pipe, TimeSpan.FromMilliseconds(starts > 1 ? 3000 : 500), ct);
        if (extra is not null)
        {
            await extra.DisposeAsync();
            await AcpBridge.ShutdownAsync(lab.Pipe); // Only this test's isolated pipe.
            Assert.Fail($"An extra pilot service appeared after shutdown ({starts} starts).");
        }
        Assert.AreEqual(1, starts, "Two readers must share a single service launch.");
    }

    static async Task RecoverPilotBridgesAsync(string name, bool crash, string[]? directories = null)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string[] tabs = [sample.First, sample.Second, sample.Watch];
        var expected = new Dictionary<string, List<JsonObject>>();
        var file = Path.Combine(sample.Home, "pilot-events.jsonl");
        if (directories is null)
        {
            foreach (var line in File.ReadLines(file))
            {
                var record = JsonNode.Parse(line)!;
                var root = (string)record["sessionId"]!;
                if (!tabs.Contains(root)) continue;
                if (!expected.TryGetValue(root, out var rows)) expected.Add(root, rows = []);
                rows.Add(record["update"]!.AsObject());
            }
        }
        else using (var history = File.CreateText(file))
        {
            foreach (var (root, directory) in tabs.Zip(directories))
                expected.Add(root, CopyReplay(root, directory, history));
        }

        var service = await lab.StartAsync(PilotMode, ct);
        Task<string> first, second;
        await using (var a = await lab.ClientAsync(PilotMode, true, ct))
        await using (var b = await lab.ClientAsync(PilotMode, true, ct))
        {
            first = a.BridgeErrors!;
            second = b.BridgeErrors!;
            foreach (var tab in tabs) await a.Resume(tab, ct);
            await Verify(a, 1);
            foreach (var tab in tabs.Reverse()) await b.Resume(tab, ct);
            await Verify(b, 1);
            await lab.CheckHostAsync(a, 1, ct);
            Assert.HasCount(3, lab.Calls("session/resume"));

            if (crash) await lab.CrashServiceAsync();
            else await lab.StopAsync(restart: true);
            await Task.WhenAll(Verify(a, 2), Verify(b, 2));
            await lab.CheckHostAsync(b, 1, ct);
        }
        await lab.StopReattachedAsync();
        await CheckSingleLaunchAsync(lab, first, second, ct);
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
