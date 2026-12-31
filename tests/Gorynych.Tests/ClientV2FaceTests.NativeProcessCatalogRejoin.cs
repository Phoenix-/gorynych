using System.Text.Json.Nodes;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    public async Task NativeProcessCatalogRejoinDeliversWhileAsyncFormRemainsOpen()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare("codex-acp");
        SetupPair(sample, lab, large: false);
        lab.ConfigureCatalog(peers: true);
        await using var observer = new PairObserver(sample.Home);
        var marker = Path.Combine(sample.Home, "form-on-prompt");
        File.WriteAllText(marker, "async");
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var question = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await lab.StartAsync(CatalogMode, ct);
        await using (var sender = await lab.ClientAsync(CatalogMode, true, ct))
        {
            await sender.Resume(sample.Second, ct);
            await using (var first = await lab.ClientAsync(CatalogMode, true, ct, forms: true))
            {
                first.Rpc.RequestHandler = (_, token) =>
                {
                    question.TrySetResult();
                    return answer.Task.WaitAsync(token);
                };
                await first.Resume(sample.First, ct);
                await PeerStatus(sender, 2, ct);
                await PilotSend(first, sample.First, ct);
                await PilotWait(first, sample.First, "Amber reply 2", ct);
                await first.WaitForTurn(ct);
                await question.Task.WaitAsync(ct);
                File.Delete(marker);
            }
            await using var tools = PairTools((await observer.Servers.WaitAsync(ct))[sample.Second]);
            await tools.InitializeAsync(ct);
            await tools.CallAsync(false, sample.First, "waiting for reader", false, ct);
            await PeerStatus(sender, 2, ct, pending: 1);
            Assert.HasCount(1, lab.Calls("session/prompt"));

            await using var returned = await lab.ClientAsync(CatalogMode, true, ct, forms: true);
            returned.Rpc.RequestHandler = (_, token) => answer.Task.WaitAsync(token);
            await returned.Resume(sample.First, ct);
            await PeerStatus(sender, 2, ct);
            await PilotWait(returned, sample.First, "Amber reply 3", ct);
            Assert.HasCount(2, lab.Calls("session/resume"));
            var prompts = lab.Calls("session/prompt");
            Assert.HasCount(2, prompts);
            StringAssert.Contains((string)prompts[1]["params"]!["prompt"]![0]!["text"]!, "waiting for reader");
            answer.SetResult(new JsonObject { ["action"] = "decline" });
        }
        await lab.StopAsync(restart: false);
    }
}
