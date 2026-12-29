using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One adapter serves the two requests in order. With a slow editor,
    // the second tab can be silent longer than the handshake timeout.
    [TestMethod, DoNotParallelize]
    public async Task NativeProcessStreamsBothTabsAcrossOneBridgeRestart()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        const int rows = 2048;
        var slow = Environment.GetEnvironmentVariable("GORYNYCH_TEST_STREAM_RECONNECT_SLOW") == "1";
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        string[] roots = [sample.First, sample.Second];
        var bodies = new[] { new string('a', 1792), new string('b', 1792) };
        using (var file = File.AppendText(Path.Combine(sample.Home, "pilot-events.jsonl")))
            for (int side = 0; side < 2; side++)
                for (int i = 0; i < rows; ++i)
                    file.WriteLine(new JsonObject
                    {
                        ["sessionId"] = roots[side],
                        ["update"] = new JsonObject
                        {
                            ["sessionUpdate"] = "agent_message", ["messageId"] = "prior-" + i,
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = bodies[side] }),
                        },
                    }.ToJsonString());

        await lab.StartAsync(PilotMode, ct);
        var bridge = await lab.ClientAsync(PilotMode, true, ct);
        await using (bridge)
        {
            var timer = new Stopwatch();
            int[] seen = [0, 0], markers = [0, 0];
            long[] first = [-1, -1];
            int delayed = 0;
            string? error = null;
            var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.Rpc.NotificationHandler = async (method, p) =>
            {
                if (method != "session/update" || p?["update"] is not JsonObject row) return;
                int side = Array.IndexOf(roots, (string?)p["sessionId"]);
                if (side < 0) { error ??= "unknown route"; return; }
                if ((string?)row["sessionUpdate"] == "replay_complete") markers[side]++;
                if ((string?)row["messageId"] is not { } id || !id.StartsWith("prior-", StringComparison.Ordinal)) return;
                int at = seen[side]++;
                if (id != "prior-" + at % rows || (string?)row["content"]?[0]?["text"] != bodies[side])
                    error ??= $"Different content on tab {side} at {at}";
                if (at == rows) first[side] = timer.ElapsedMilliseconds;
                if (slow && at >= rows && delayed++ < 600) await Task.Delay(120, ct);
                if (seen.All(n => n >= rows * 2)) restored.TrySetResult();
            };
            foreach (var root in roots) await bridge.Resume(root, ct);
            CollectionAssert.AreEqual(new[] { rows, rows }, seen);
            await lab.CheckHostAsync(bridge, 1, ct);
            timer.Start();
            await lab.StopAsync(restart: true);
            await Task.WhenAny(restored.Task, bridge.Rpc.Completion).WaitAsync(ct);
            Assert.IsTrue(restored.Task.IsCompletedSuccessfully, $"Closed with {seen[0]}/{seen[1]} rows");
            await lab.CheckHostAsync(bridge, 1, ct);
            Console.WriteLine($"RESTORE firstMs={first[0]}/{first[1]} totalMs={timer.ElapsedMilliseconds}");
            Assert.IsNull(error);
            CollectionAssert.AreEqual(new[] { 2 * rows, 2 * rows }, seen);
            CollectionAssert.AreEqual(new[] { 1, 1 }, markers);
            if (slow) Assert.IsTrue(first.Max() - first.Min() >= 60000L, "The two histories did not queue.");
        }
        await lab.StopReattachedAsync();
        StringAssert.Contains(await bridge.BridgeErrors!, "connected again; 2 sessions resumed");
        CollectionAssert.AreEquivalent(roots.Concat(roots).ToArray(),
            lab.Calls("session/resume").Select(c => (string)c["params"]!["sessionId"]!).ToArray());
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk("prior-0", bodies[0], bodies[1]);
    }
}
