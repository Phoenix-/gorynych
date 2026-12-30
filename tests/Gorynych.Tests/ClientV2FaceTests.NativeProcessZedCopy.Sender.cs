using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Prepare a durable but unstarted letter through the real coordinator.
    // The test service must discover both roots on fresh editor openings.
    static async Task<string> QueueBeforeCatalogStart(ProcessLab lab, PilotCase sample, string agent,
        string senderCwd, string recipientCwd, CancellationToken ct)
    {
        var path = Path.Combine(lab.Data, "Gorynych-native-coordination");
        await using var coordinator = NativeCoordinator.Start(new(Environment.ProcessPath!, path));
        using var from = coordinator.Offer(agent, sample.First)!;
        using var to = coordinator.Offer(agent, sample.Second)!;
        Assert.IsTrue(from.Publish(sample.First, senderCwd, null, (_, _) => throw new InvalidOperationException()));
        Assert.IsTrue(to.Publish(sample.Second, recipientCwd, null, (_, _) => throw new InvalidOperationException()));
        var id = Guid.NewGuid().ToString("N");
        var answer = await coordinator.RequestAsync(GorynychProtocol.MethodSendMessage, new JsonObject
        {
            ["sessionId"] = sample.Second, ["text"] = "held until the correct opening", ["delivery"] = "queue",
            ["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaPeerToken] = from.Server.Args[4], [GorynychProtocol.MetaMessageRequestId] = id,
            },
        }, ct);
        Assert.AreEqual("accepted", (string?)answer?["status"]);
        Assert.IsTrue(coordinator.Status() is { Pending: 1, Uncertain: 0, InFlight: 0 });
        return id;
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "recipient-first")]
    [DataRow("claude-acp", "recipient-first")]
    [DataRow("codex-acp", "different-workspace")]
    [DataRow("claude-acp", "different-workspace")]
    [DataRow("codex-acp", "ordinary")]
    [DataRow("claude-acp", "ordinary")]
    public async Task NativeProcessZedCopyChecksTheSenderBeforeAskingForDelayedPermission(string name, string order)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(80));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string cwd = SetupPair(sample, lab, false);
        bool replaced = order == "different-workspace";
        bool ordinary = order == "ordinary";
        lab.ConfigureCatalog(peers: true);
        var id = await QueueBeforeCatalogStart(lab, sample, name, replaced ? TestDirs.New() : lab.Workspace, cwd, ct);
        await using var observed = new PairObserver(sample.Home, ordinary ? 1 : 2);
        if (!ordinary)
        {
            var mode = name == "codex-acp" ? "agent-full-access" : "bypassPermissions";
            File.WriteAllLines(Path.Combine(sample.Home, "peer-mode"), [sample.Second, mode, "reply"]);
        }
        await lab.StartAsync(CatalogMode, ct);
        var cards = new ConcurrentQueue<string>();
        await using (var user = await lab.ClientAsync(CatalogMode, true, ct))
        {
            user.Rpc.RequestHandler = (req, token) =>
            {
                if (req.Method != "session/request_permission") throw new InvalidOperationException(req.Method);
                cards.Enqueue((string)req.Params!["sessionId"]!);
                return Task.FromResult<JsonNode?>(new JsonObject
                {
                    ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = "decline" },
                });
            };
            await PeerStatus(user, 0, ct, pending: 1);
            if (replaced)
            {
                await user.Resume(sample.First, ct);
                await PeerStatus(user, 1, ct, pending: 1);
            }
            await user.Resume(sample.Second, ct);
            if (ordinary)
            {
                // Ordinary mail can proceed without waking the sender.
                await PilotWait(user, sample.Second, "Blue reply 2", ct);
                await PeerStatus(user, 1, ct);
            }
            else if (!replaced)
            {
                await PeerStatus(user, 1, ct, pending: 1);
                Assert.IsEmpty(cards);
                await user.Resume(sample.First, ct);
                await PeerStatus(user, 2, ct, rejected: 1);
                Assert.AreEqual(sample.First, cards.Single());
            }
            else
            {
                // A new sender with the same root in another workspace
                // cannot consent to a previous workspace's queued letter.
                await PeerStatus(user, 2, ct, pending: 1);
            }
            if (ordinary || replaced) Assert.IsEmpty(cards);
            Assert.HasCount(ordinary ? 1 : 2, await observed.Servers.WaitAsync(ct));
        }
        await lab.StopAsync(restart: false);
        var db = Path.Combine(lab.Data, "Gorynych-native-coordination", "coordinator.db");
        var saved = new MailboxStore(db).Find(id)!;
        // A terminal refusal also leaves the queue. Only a successful
        // insertion has an ACP receipt and no error.
        Assert.AreEqual(!replaced, (bool?)saved["delivered"] == true);
        Assert.AreEqual(ordinary, saved["acpSubmission"]?["messageId"] is not null);
        Assert.AreEqual(!ordinary && !replaced, saved["error"] is not null);
        Assert.HasCount(ordinary ? 1 : 0, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("_session/steering"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
    }
}
