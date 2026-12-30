using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    public Task NativeProcessPilotPairCanSteerBothActiveRootsAndLinkBothReplies() =>
        ExercisePair(async (sample, lab, editor, pair, servers, ct) =>
        {
            string a = sample.First, b = sample.Second;
            await using var first = PairTools(servers[a]);
            await using var second = PairTools(servers[b]);
            await Task.WhenAll(first.InitializeAsync(ct), second.InitializeAsync(ct));
            string hold = Path.Combine(sample.Home, "await-cancel");
            foreach (var id in lab.PilotWriters)
            {
                File.WriteAllText(hold, id);
                await PilotSend(editor, id, ct, "two human turns");
                await pair.Until(s => s["roots"]!.AsArray().Any(r =>
                    (string?)r!["id"] == id && (string?)r["activity"] == "running"), ct);
            }
            File.WriteAllText(hold, "");
            var busy = await pair.Expect("status", "ready", ct);
            Assert.IsTrue(busy["roots"]!.AsArray().All(r => (string?)r!["activity"] == "running"));
            var ids = await Task.WhenAll(first.CallAsync(false, b, "same correction", true, ct),
                second.CallAsync(false, a, "same correction", true, ct));
            Assert.AreNotEqual(ids[0], ids[1]);
            await pair.Until(s => (int?)s["delivered"] == 2, ct);
            await Task.WhenAll(second.CallAsync(true, ids[0]!, "same response", false, ct),
                first.CallAsync(true, ids[1]!, "same response", false, ct));
            var done = await pair.Until(s => (int?)s["delivered"] == 4, ct);
            Assert.AreEqual(0, (int?)done["pending"]);
            Assert.AreEqual(0, (int?)done["uncertain"]);
            await pair.Expect("stop", "stopped", ct);
            var corrections = lab.Calls(GorynychProtocol.MethodSteering);
            var prompts = lab.Calls("session/prompt");
            Assert.HasCount(2, corrections);
            Assert.HasCount(4, prompts);
            foreach (var (index, actor, recipient) in new[] { (0, a, b), (1, b, a) })
            {
                var injection = corrections.Single(c => (string?)c["params"]!["sessionId"] == recipient);
                StringAssert.Contains((string)injection["params"]!["prompt"]![0]!["text"]!, "message_id " + ids[index]);
                var linked = prompts.Skip(2).Single(c => (string?)c["params"]!["sessionId"] == actor);
                StringAssert.Contains((string)linked["params"]!["prompt"]![0]!["text"]!, "reply_to " + ids[index]);
            }
        });
}
