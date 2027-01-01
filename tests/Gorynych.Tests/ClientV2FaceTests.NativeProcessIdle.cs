using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Exercise the real service clock, its quiet period, and the actual
    // service-to-host wire. The normal suite uses ManualTime in NativeIdle.
    [TestMethod, DoNotParallelize]
    public async Task NativeProcessIdleUnloadAtTheDefaultDeadline()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_IDLE") != "1")
            Assert.Inconclusive("Set GORYNYCH_TEST_NATIVE_IDLE=1 for the ten-minute process test.");
        using var limit = new CancellationTokenSource(ConductorOptions.DefaultUnloadAfter + TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        await Task.WhenAll(Run("codex-acp", "continue"), Run("claude-acp", "read"));

        async Task Run(string name, string mode)
        {
            var home = TestDirs.New();
            var root = Guid.NewGuid().ToString();
            File.WriteAllText(Path.Combine(home, "root.txt"), root);
            var history = Path.Combine(home, "source.jsonl");
            File.WriteAllLines(history, [
                """{"sessionUpdate":"user_message","messageId":"u","content":[{"type":"text","text":"idle test question"}]}""",
                """{"sessionUpdate":"agent_message","messageId":"a","content":[{"type":"text","text":"idle test answer"}]}""",
            ]);
            await using var lab = new ProcessLab(name, home, root);
            Console.WriteLine($"{name} {mode} evidence={home}");
            await lab.StartAsync(mode, ct);
            Stopwatch elapsed;
            await using (var direct = await lab.ClientAsync(mode, false, ct))
            {
                await using (var ordinary = await lab.ClientAsync(mode, true, ct))
                {
                    await Task.WhenAll(ordinary.Resume(root, ct), direct.Resume(root, ct));
                    await lab.CheckHostAsync(direct, 1, ct);
                    if (mode == "continue")
                    {
                        var reply = await ordinary.Rpc.SendRequestAsync("session/prompt", Prompt("idle test submission", root), ct);
                        await Task.WhenAll(ordinary.WaitForTurn(ct), direct.WaitForTurn(ct));
                        Assert.AreEqual((string?)reply?["messageId"], NativeMessages(direct.Rows)[2].Id);
                    }
                    Check(ordinary);
                    Check(direct);
                    Assert.IsEmpty(lab.Calls("session/close"));
                }
                Assert.IsEmpty(lab.Calls("session/close"));
                elapsed = Stopwatch.StartNew();
            }
            await WaitForNativeIdleCloseAsync(lab, name, root, elapsed, ct);
            await using (var reopened = await lab.ClientAsync(mode, false, ct))
            {
                await reopened.Resume(root, ct);
                Check(reopened);
            }
            await lab.StopAsync(false);
            Assert.HasCount(2, lab.Calls("session/resume"));
            Assert.HasCount(mode == "continue" ? 1 : 0, lab.Calls("session/prompt"));
            Assert.HasCount(1, lab.Calls("session/close"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
            lab.CheckDisk("idle test question", "idle test answer", "idle test submission");

            void Check(ProcessReader reader)
            {
                var expected = NativeMessages(File.ReadLines(history).Select(l => JsonNode.Parse(l)!.AsObject()));
                Assert.AreEqual(mode == "continue" ? 4 : 2, expected.Length);
                CollectionAssert.AreEqual(expected, NativeMessages(reader.Rows));
                Assert.AreEqual(1, reader.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            }
        }
    }

    // The service can see the pipe close before the test reader finishes
    // disposal. Measure from just before disconnect so slow client cleanup
    // cannot make a full idle interval appear shorter than it was.
    static async Task WaitForNativeIdleCloseAsync(ProcessLab lab, string name, string root,
        Stopwatch elapsed, CancellationToken ct)
    {
        var cleanup = elapsed.Elapsed;
        var deadline = ConductorOptions.DefaultUnloadAfter;
        var delay = deadline - TimeSpan.FromSeconds(5) - cleanup;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
        Assert.IsEmpty(lab.Calls("session/close"));
        await LinkHarness.Until(() => lab.Calls("session/close").Length != 0, "automatic session/close", 45000).WaitAsync(ct);
        var observed = elapsed.Elapsed;
        Console.WriteLine($"{name} unattended close observed at {observed.TotalSeconds:F2}s (client cleanup {cleanup.TotalSeconds:F2}s)");
        Assert.IsTrue(observed >= deadline - TimeSpan.FromSeconds(1));
        var close = lab.Calls("session/close").Single();
        Assert.AreEqual(root, (string?)close["params"]?["sessionId"]);
        Assert.IsNull(close["params"]?["_meta"]);
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessIdleUnloadAtThePilotHost()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_IDLE") != "1")
            Assert.Inconclusive("Set GORYNYCH_TEST_NATIVE_IDLE=1 for the ten-minute process test.");
        using var limit = new CancellationTokenSource(ConductorOptions.DefaultUnloadAfter + TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        await Task.WhenAll(RunPilot("codex-acp"), RunPilot("claude-acp"));

        async Task RunPilot(string name)
        {
            var sample = new PilotCase();
            await using var lab = sample.Prepare(name);
            var service = await lab.StartAsync(PilotMode, ct);
            string created;
            await using (var kept = await lab.ClientAsync(PilotMode, true, ct))
            {
                await kept.Resume(sample.First, ct);
                Stopwatch elapsed;
                await using (var leaving = await lab.ClientAsync(PilotMode, false, ct))
                {
                    created = await PilotNew(leaving, lab.Workspace, ct);
                    await lab.CheckHostAsync(leaving, 1, ct);
                    Assert.AreEqual("input-1", await PilotSend(leaving, created, ct));
                    await leaving.WaitForTurn(ct);
                    CollectionAssert.AreEqual(new[] { "New sample 5 reply 1" }, PilotAnswers(leaving, created));
                    elapsed = Stopwatch.StartNew();
                }

                // Both tabs can take input. Sending from the live one advances
                // the shared stream without changing the abandoned tab's state.
                var closed = WaitForNativeIdleCloseAsync(lab, name, created, elapsed, ct);
                Assert.AreEqual("input-2", await PilotSend(kept, sample.First, ct));
                await kept.WaitForTurn(ct);
                await closed;
                await lab.CheckHostAsync(kept, 1, ct);

                // The adapter closed the new dialog. The same host can still
                // attest its publication when a fresh service takes over.
                await lab.StopAsync(restart: true);
                await LinkHarness.Until(() => PilotAnswers(kept, sample.First).Length == 4,
                    "remaining pilot tab restored", 25000).WaitAsync(ct);
                var status = await kept.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
                Assert.AreNotEqual(service, (int)status!["processId"]!);
                await lab.CheckHostAsync(kept, 1, ct);
                var page = await DiscoveryList(kept, null, ct);
                Assert.IsTrue(page["sessions"]!.AsArray().Any(s => (string?)s!["sessionId"] == created));
                Assert.IsFalse(kept.Routed.Any(r => r.Address == created));
                await kept.Resume(created, ct);
                CollectionAssert.AreEqual(new[] { "New sample 5 reply 1" }, PilotAnswers(kept, created));
                Assert.AreEqual("input-2", await PilotSend(kept, created, ct));
                await LinkHarness.Until(() => kept.Routed.Any(r => r.Address == created && TurnEnd(r.Update)),
                    "reopened pilot turn ended", 15000).WaitAsync(ct);
                CollectionAssert.AreEqual(new[] { "New sample 5 reply 1", "New sample 5 reply 2" }, PilotAnswers(kept, created));
            }
            await lab.StopReattachedAsync();
            Assert.HasCount(1, lab.Calls("session/new"));
            Assert.HasCount(1, lab.Calls("session/close"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
            CollectionAssert.AreEqual(new[] { created, sample.First, created },
                lab.Calls("session/prompt").Select(c => (string)c["params"]!["sessionId"]!).ToArray());
            CollectionAssert.AreEqual(new[] { sample.First, sample.First, created },
                lab.Calls("session/resume").Select(c => (string)c["params"]!["sessionId"]!).ToArray());
            lab.CheckDisk(PilotText, "New sample", "Amber reply");
        }
    }

    [TestMethod, DoNotParallelize]
    public async Task NativeProcessIdleUnloadAtTheSharedHost()
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_IDLE") != "1")
            Assert.Inconclusive("Set GORYNYCH_TEST_NATIVE_IDLE=1 for the ten-minute process test.");
        using var limit = new CancellationTokenSource(ConductorOptions.DefaultUnloadAfter + TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        await Task.WhenAll(RunPair("codex-acp"), RunPair("claude-acp"));

        async Task RunPair(string name)
        {
            var sample = new DiscoveryCase();
            await using var lab = sample.Prepare(name);
            sample.History(active: sample.First);
            Console.WriteLine($"{name} {ReadMany} evidence={sample.Home}");
            await lab.StartAsync(ReadMany, ct);
            await using (var kept = await lab.ClientAsync(ReadMany, true, ct))
            {
                Stopwatch elapsed;
                await using (var leaving = await lab.ClientAsync(ReadMany, false, ct))
                {
                    await Task.WhenAll(kept.Resume(sample.First, ct), leaving.Resume(sample.Second, ct));
                    await lab.CheckHostAsync(kept, 1, ct);
                    CheckDiscoveryReader(kept, sample, sample.First);
                    CheckDiscoveryReader(leaving, sample, sample.Second);
                    Assert.IsTrue(kept.Rows.Any(row => row["background"] is JsonArray { Count: 1 }));
                    elapsed = Stopwatch.StartNew();
                }

                // An update in the other tab advances the same ring. The idle
                // tab can still close, even though its position is older.
                var closed = WaitForNativeIdleCloseAsync(lab, name, sample.Second, elapsed, ct);
                File.WriteAllText(Path.Combine(sample.Home, "release-first"), "");
                await LinkHarness.Until(() => kept.Rows.Any(r => r["background"] is JsonArray { Count: 0 }),
                    "other terminal finished", 15000).WaitAsync(ct);
                await closed;
                await lab.CheckHostAsync(kept, 1, ct);
                await using var joining = await lab.ClientAsync(ReadMany, false, ct);
                await Task.WhenAll(joining.Resume(sample.First, ct), joining.Resume(sample.Second, ct));
                CheckDiscoveryReader(joining, sample, sample.First);
                CheckDiscoveryReader(joining, sample, sample.Second);
                CheckDiscoveryReader(kept, sample, sample.First);
            }
            await lab.StopAsync(false);
            var opens = lab.Calls("session/resume");
            Assert.AreEqual(1, opens.Count(c => (string?)c["params"]?["sessionId"] == sample.First));
            Assert.AreEqual(2, opens.Count(c => (string?)c["params"]?["sessionId"] == sample.Second));
            Assert.HasCount(1, lab.Calls("session/close"));
            Assert.IsEmpty(lab.Calls("session/cancel"));
            Assert.IsEmpty(lab.Calls("session/prompt"));
            lab.CheckDisk("shared question", sample.Answer(sample.First), sample.Answer(sample.Second));
        }
    }
}
