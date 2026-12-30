using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Only the private fixture from NativeProcessPilotBusyReconnectLive.
    // Reopen it as a viewer on a different pipe. No prompt or tool access.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public Task NativeProcessPilotIdleAfterBusyReconnectLive(string name, string variable)
        => ReopenAfterNativeCloseAsync(name, variable, automatic: true);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public Task NativeProcessPilotReopenAfterCloseLive(string name, string variable)
        => ReopenAfterNativeCloseAsync(name, variable, automatic: false);

    static async Task ReopenAfterNativeCloseAsync(string name, string variable, bool automatic)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            automatic && Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_IDLE") != "1" ||
            !Guid.TryParseExact(Environment.GetEnvironmentVariable("GORYNYCH_BUSY_IDLE_FIXTURE"), "N", out var id) ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires the busy reconnect fixture, {variable}, live opt-in and idle opt-in for the timer.");
            return;
        }

        var seed = Path.Combine(Path.GetTempPath(), "gorynych-tests", id.ToString("N"));
        var info = File.ReadAllLines(Path.Combine(seed, "root.txt"));
        Assert.HasCount(7, info);
        if (name != info[2]) Assert.Inconclusive("The recording belongs to the other adapter.");
        var (root, cwd) = (info[0], info[1]);
        Assert.AreEqual(Path.Combine(seed, "workspace"), cwd);
        Assert.IsTrue(Directory.Exists(cwd) && Guid.TryParse(root, out _));
        var expected = NativeMessages(File.ReadLines(Path.Combine(seed, "cold.jsonl"))
            .Select(line => JsonNode.Parse(line)!.AsObject()), trim: false);
        Assert.AreEqual(4, expected.Count(m => m.Kind == "user_message"));
        Assert.AreEqual(info[3], expected[0].Id);
        Assert.AreEqual(info[6], expected[^1].Text.Trim());

        using var limit = new CancellationTokenSource(ConductorOptions.DefaultUnloadAfter + TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var home = TestDirs.New();
        Console.WriteLine($"Native idle {name} evidence={home}");
        await using var lab = new ProcessLab(name, home, root, NativeProcessTrace(home, Path.GetFullPath(entry), root, readBoundaries: true), cwd)
        {
            PilotViewers = [root],
        };
        await lab.StartAsync(PilotMode, ct);
        Stopwatch elapsed;
        await using (var first = await lab.ClientAsync(PilotMode, true, ct))
        {
            await ReadAsync(first, "opened");
            Assert.IsEmpty(lab.Calls("session/close"));
            if (!automatic) await DiscoveryClose(first, root, ct);
            elapsed = Stopwatch.StartNew();
        }
        if (automatic) await WaitForNativeIdleCloseAsync(lab, name, root, elapsed, ct);
        Assert.HasCount(1, lab.Calls("session/close"));
        await using (var again = await lab.ClientAsync(PilotMode, true, ct)) await ReadAsync(again, "reopened");
        await lab.StopAsync(false);
        Assert.HasCount(2, lab.Calls("session/resume"));
        Assert.HasCount(1, lab.Calls("session/close"));
        foreach (var method in new[] { "session/new", "session/prompt", GorynychProtocol.MethodSteering, "session/cancel" })
            Assert.IsEmpty(lab.Calls(method), method);
        lab.CheckDisk(info[4], info[5], info[6]);

        async Task ReadAsync(ProcessReader reader, string capture)
        {
            await reader.Resume(root, ct);
            await lab.CheckHostAsync(reader, 1, ct);
            await LinkHarness.Until(() => reader.Rows.LastOrDefault(r => (string?)r["sessionUpdate"] == "state_update")
                is { } state && (string?)state["state"] == "idle" && state["background"] is JsonArray { Count: 0 },
                "current idle with no background", 30000).WaitAsync(ct);
            File.WriteAllLines(Path.Combine(home, capture + ".jsonl"), reader.Rows.Select(row => row.ToJsonString()));
            Assert.IsTrue(reader.Routed.All(r => r.Address == root));
            Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            var history = reader.Rows.TakeWhile(r => (string?)r["sessionUpdate"] != "replay_complete");
            Assert.IsTrue(expected.SequenceEqual(NativeMessages(history, trim: false)));
        }
    }
}
