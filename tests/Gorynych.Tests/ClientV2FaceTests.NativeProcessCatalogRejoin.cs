using System.Text.Json.Nodes;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    public Task NativeProcessCatalogRejoinDeliversWhileAsyncFormRemainsOpen() => RejoinWithForm(null);

    [TestMethod, DoNotParallelize]
    [DataRow("ask")]
    [DataRow("decline")]
    public Task NativeProcessCatalogRejoinRequiresReturningSenderApproval(string choice) => RejoinWithForm(choice);

    static async Task RejoinWithForm(string? choice)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        SetupPair(sample, lab, large: false);
        bool needsApproval = choice is not null;
        var source = needsApproval ? sample.First : sample.Second;
        var target = needsApproval ? sample.Second : sample.First;
        if (needsApproval)
            File.WriteAllLines(Path.Combine(sample.Home, "peer-mode"), [target, "agent-full-access", "reply"]);
        lab.ConfigureCatalog(peers: true);
        await using var observer = new PairObserver(sample.Home);
        var marker = Path.Combine(sample.Home, "form-on-prompt");
        File.WriteAllText(marker, "async");
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var question = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await lab.StartAsync(CatalogMode, ct);
        await using (var kept = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await kept.Resume(sample.Second, ct);
            await using (var first = await lab.ClientAsync(CatalogMode, true, ct, forms: true))
            {
                first.Rpc.RequestHandler = (_, token) =>
                {
                    question.TrySetResult();
                    return answer.Task.WaitAsync(token);
                };
                await first.Resume(sample.First, ct);
                await PeerStatus(kept, 2, ct);
                await PilotSend(first, sample.First, ct);
                await PilotWait(first, sample.First, "Amber reply 2", ct);
                await first.WaitForTurn(ct);
                await question.Task.WaitAsync(ct);
                File.Delete(marker);
            }
            await using var tools = PairTools((await observer.Servers.WaitAsync(ct))[source]);
            await tools.InitializeAsync(ct);
            await tools.CallAsync(false, target, "waiting for reader", false, ct);
            await PeerStatus(kept, 2, ct, pending: 1);
            Assert.HasCount(1, lab.Calls("session/prompt"));

            await using var returned = await lab.ClientAsync(CatalogMode, true, ct, forms: true);
            var card = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var decision = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int permissions = 0;
            returned.Rpc.RequestHandler = (req, token) =>
            {
                if (req.Method == "elicitation/create") return answer.Task.WaitAsync(token);
                Assert.AreEqual("session/request_permission", req.Method);
                Interlocked.Increment(ref permissions);
                card.TrySetResult(req.Params);
                return decision.Task.WaitAsync(token);
            };
            await returned.Resume(sample.First, ct);
            if (needsApproval)
            {
                var request = await card.Task.WaitAsync(ct);
                Assert.AreEqual(source, (string?)request!["sessionId"]);
                Assert.HasCount(1, lab.Calls("session/prompt"));
                decision.SetResult(new JsonObject
                {
                    ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = choice },
                });
            }
            bool declined = choice == "decline";
            await PeerStatus(kept, 2, ct, rejected: declined ? 1 : 0);
            if (!declined)
                await PilotWait(needsApproval ? kept : returned, target, needsApproval ? "Blue reply 2" : "Amber reply 3", ct);
            Assert.AreEqual(needsApproval ? 1 : 0, permissions);
            Assert.HasCount(2, lab.Calls("session/resume"));
            var prompts = lab.Calls("session/prompt");
            Assert.HasCount(declined ? 1 : 2, prompts);
            if (!declined)
                StringAssert.Contains((string)prompts[1]["params"]!["prompt"]![0]!["text"]!, "waiting for reader");
            answer.SetResult(new JsonObject { ["action"] = "decline" });
        }
        await lab.StopAsync(restart: false);
    }
}
