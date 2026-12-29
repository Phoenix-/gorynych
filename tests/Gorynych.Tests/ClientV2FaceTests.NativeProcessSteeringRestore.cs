using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // One editor connection recovers both tabs. Their initial prompts
    // have the same ID and text. Steer them in the reverse order.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessPilotSteerRestoresBothTabs(string name, bool crash)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string[] tabs = [sample.First, sample.Second];
        foreach (var tab in tabs) SeedPagedPilot(sample, tab);
        File.WriteAllText(Path.Combine(sample.Home, "steering"), name == "codex-acp" ? "chunk" : "ack-first");
        var service = await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        {
            int Idles(string tab) => user.Routed.Count(r => r.Address == tab && (string?)r.Update["state"] == "idle");
            int Ends(string tab) => user.Routed.Count(r => r.Address == tab && TurnEnd(r.Update));
            foreach (var tab in tabs) await user.Resume(tab, ct);
            await LinkHarness.Until(() => tabs.All(tab => Idles(tab) > 0), "both tabs ready").WaitAsync(ct);
            await lab.CheckHostAsync(user, 1, ct);
            var prior = tabs.ToDictionary(tab => tab, Idles);
            if (crash) await lab.CrashServiceAsync();
            else await lab.StopAsync(restart: true);
            await LinkHarness.Until(() => tabs.All(tab => Idles(tab) > prior[tab]),
                "both tabs restored on the same connection", 25000).WaitAsync(ct);
            var status = await user.Rpc.SendRequestAsync(GorynychProtocol.MethodStatus, new JsonObject(), ct);
            Assert.AreNotEqual(service, (int)status!["processId"]!);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.IsEmpty(lab.Calls("session/prompt"));
            Assert.IsEmpty(lab.Calls(GorynychProtocol.MethodSteering));

            foreach (var tab in tabs)
            {
                Assert.AreEqual(2, user.Routed.Count(r => r.Address == tab && (string?)r.Update["messageId"] == "earlier-519"));
                File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), tab);
                Assert.AreEqual("input-2", await PilotSend(user, tab, ct));
                await LinkHarness.Until(() => PilotRunning(user, tab), "tab running").WaitAsync(ct);
            }
            var blue = await Correct(sample.Second, "update Blue");
            Assert.AreEqual(0, Ends(sample.First));
            var amber = await Correct(sample.First, "update Amber");
            Assert.AreNotEqual(amber, blue);
            Assert.IsTrue(tabs.All(tab => Ends(tab) == 1));

            async Task<string> Correct(string tab, string text)
            {
                var response = await user.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(tab, text), ct);
                Assert.AreEqual("injected", (string?)response?["outcome"]);
                Assert.IsNull(response?["_meta"]?[SteeringId]);
                await LinkHarness.Until(() => Ends(tab) == 1, "corrected tab finished").WaitAsync(ct);
                var input = user.Routed.Single(r => r.Address == tab && Guid.TryParse((string?)r.Update["messageId"], out _));
                var id = (string)input.Update["messageId"]!;
                var body = input.Update["content"];
                Assert.AreEqual(text, (string?)(body is JsonArray ? body[0] : body)?["text"]);
                Assert.AreEqual("received " + id, PilotAnswers(user, tab).Last());
                var other = tab == sample.First ? sample.Second : sample.First;
                Assert.IsFalse(user.Routed.Any(r => r.Address == other && (string?)r.Update["messageId"] == id));
                Assert.IsFalse(PilotAnswers(user, other).Contains("received " + id));
                return id;
            }
        }
        await lab.StopReattachedAsync();
        Assert.HasCount(1, lab.Calls("initialize"));
        CollectionAssert.AreEquivalent(tabs.Concat(tabs).ToArray(), Addresses("session/resume"));
        CollectionAssert.AreEqual(tabs, Addresses("session/prompt"));
        CollectionAssert.AreEqual(tabs.Reverse().ToArray(), Addresses(GorynychProtocol.MethodSteering));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(PilotText, "update Blue", "update Amber");

        string[] Addresses(string method) => lab.Calls(method).Select(call => (string)call["params"]!["sessionId"]!).ToArray();
    }
}
