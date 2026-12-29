using System.Text.Json.Nodes;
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
            }
            await WaitForNativeIdleCloseAsync(lab, name, root, ct);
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

    static async Task WaitForNativeIdleCloseAsync(ProcessLab lab, string name, string root, CancellationToken ct)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var deadline = ConductorOptions.DefaultUnloadAfter;
        await Task.Delay(deadline - TimeSpan.FromSeconds(5), ct);
        Assert.IsEmpty(lab.Calls("session/close"));
        await LinkHarness.Until(() => lab.Calls("session/close").Length != 0, "automatic session/close", 45000).WaitAsync(ct);
        Console.WriteLine($"{name} unattended close observed at {elapsed.Elapsed.TotalSeconds:F2}s");
        Assert.IsTrue(elapsed.Elapsed >= deadline - TimeSpan.FromSeconds(1));
        var close = lab.Calls("session/close").Single();
        Assert.AreEqual(root, (string?)close["params"]?["sessionId"]);
        Assert.IsNull(close["params"]?["_meta"]);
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
                await using (var leaving = await lab.ClientAsync(ReadMany, false, ct))
                {
                    await Task.WhenAll(kept.Resume(sample.First, ct), leaving.Resume(sample.Second, ct));
                    await lab.CheckHostAsync(kept, 1, ct);
                    CheckDiscoveryReader(kept, sample, sample.First);
                    CheckDiscoveryReader(leaving, sample, sample.Second);
                    Assert.IsTrue(kept.Rows.Any(row => row["background"] is JsonArray { Count: 1 }));
                }

                // An update in the other tab advances the same ring. The idle
                // tab can still close, even though its position is older.
                var closed = WaitForNativeIdleCloseAsync(lab, name, sample.Second, ct);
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
