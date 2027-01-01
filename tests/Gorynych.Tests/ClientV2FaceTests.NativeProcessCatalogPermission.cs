using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    public async Task NativeProcessCatalogChecksFullAccessForEachLetter(string name, bool onUpdate)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        SetupPair(sample, lab, false);
        lab.ConfigureCatalog(peers: true);
        await using var observed = new PairObserver(sample.Home);
        var mode = name == "codex-acp" ? "agent-full-access" : "bypassPermissions";
        File.WriteAllLines(Path.Combine(sample.Home, "peer-mode"), [sample.Second, mode, onUpdate ? "update" : "reply"]);
        await lab.StartAsync(CatalogMode, ct);
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await user.Resume(sample.First, ct);
            await user.Resume(sample.Second, ct);
            await PeerStatus(user, 2, ct);
            var servers = await observed.Servers.WaitAsync(ct);
            await using var tools = PairTools(servers[sample.First]);
            await tools.InitializeAsync(ct);
            var cards = new System.Collections.Concurrent.ConcurrentQueue<JsonObject>();
            var yes = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            user.Rpc.RequestHandler = (req, token) =>
            {
                if (req.Method != "session/request_permission") throw new InvalidOperationException(req.Method);
                cards.Enqueue(req.Params!.AsObject());
                return cards.Count == 1 ? Task.FromResult<JsonNode?>(Answer("decline")) : yes.Task.WaitAsync(token);
            };
            await tools.CallAsync(false, sample.Second, "first", false, ct);
            await PeerStatus(user, 2, ct, rejected: 1);
            Assert.IsEmpty(lab.Calls("session/prompt"));
            Assert.HasCount(1, cards);
            await tools.CallAsync(false, sample.Second, "second", false, ct);
            await LinkHarness.Until(() => cards.Count == 2, "second independent permission").WaitAsync(ct);
            Assert.IsEmpty(lab.Calls("session/prompt"));
            foreach (var card in cards)
            {
                Assert.AreEqual(sample.First, (string?)card["sessionId"]);
                StringAssert.Contains((string)card["title"]!, "full access");
                Assert.AreEqual("tool_call", (string?)card["subject"]?["type"]);
                Assert.IsFalse(card.ToJsonString().Contains((string)servers[sample.First]["args"]![4]!));
            }
            yes.SetResult(Answer("ask"));
            await PilotWait(user, sample.Second, "Blue reply 2", ct);
            await PeerStatus(user, 2, ct, rejected: 1);
            var request = lab.Calls("session/prompt").Single();
            Assert.AreEqual(sample.Second, (string?)request["params"]!["sessionId"]);
            StringAssert.Contains((string)request["params"]!["prompt"]![0]!["text"]!, "\nsecond\n");
        }
        await lab.StopAsync(restart: false);

        static JsonObject Answer(string selection) => new()
        {
            ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = selection },
        };
    }
}
