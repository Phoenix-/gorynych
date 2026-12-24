using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class JournalObligationTests
{
    // Same visible message and attempt identity in all cases. Only a warm rewrite
    // can copy the original service facts from a verified matching input.
    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, false, true)]
    public async Task ReportSteerRecoveryNeedsAcceptanceBeyondTextAndMessageId(bool versioned, bool warm, bool settled)
    {
        var dir = TestDirs.New();
        var agent = new TurnAgent("turns") { Steers = true };
        var hosts = new InProcessHosts(_ => agent) { WriteV2JournalRecords = versioned };
        var timeout = TimeSpan.FromSeconds(20);
        string parent, id, message;
        await using (var first = hosts.Conductor(dir, agent))
        {
            hosts.Service = first;
            await first.StartupReportRecovery.WaitAsync(timeout);
            await using var client = await TestClient.ConnectAsync(first);
            parent = await HostTests.NewSession(client);
            var child = await HostTests.NewSession(client);
            await HostTests.Prompt(client, parent, "warmup").WaitAsync(timeout);
            id = first.ReportStorage.Reserve(new ReportIdentity("turn", child, parent,
                ReportCause.Delegation, "prompt", "assignment", "message")).ReportId;
            using (var capture = first.ReportStorage.OpenCapture(id))
            {
                capture.Append("result");
                capture.Seal("ended");
                first.ReportStorage.Commit(id, capture);
            }
            first.ReportStorage.AcknowledgeProducer(id);
            var claim = first.ReportStorage.ClaimDelivery(id, parent, "host", "generation", "steer");
            first.ReportStorage.StartDelivery(id, claim.AttemptId);
            message = claim.MessageId;
            var accepted = Input(message);
            accepted["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaSteered] = true,
                [GorynychProtocol.MetaOrigin] = "report",
                [GorynychProtocol.MetaReportDelivery] = new JsonObject
                    { ["reportId"] = id, ["attemptId"] = claim.AttemptId },
            };
            // The native branch later drops this tail, forcing a real Replace on warm recovery.
            var tail = Input("removed");
            tail["content"]!["text"] = "removed by rewind";
            first.Feed(parent).Journal.AppendMany([accepted, tail]);
            if (settled) first.ReportStorage.SettleReportSteer(id, parent, claim.AttemptId, injected: true);
            await HostTests.RestartAsync(first);
            hosts.Service = null;
        }
        hosts.BreakAll();

        var path = Path.Combine(dir, "journal", SessionJournal.FileNameFor(parent));
        var journal = new SessionJournal(path, 5000, versioned);
        Assert.IsNotNull(journal.InputPosition(parent, message, steered: true));
        var plan = HistoryCatchUp.Make(warm ? journal.ReadAll() : [], [Input(message)],
            HistoryCatchUp.Replayed.All, "Test");
        Assert.AreEqual(warm ? HistoryCatchUp.Kind.Replace : HistoryCatchUp.Kind.Append, plan.Kind);
        // Install either view on the same simulated restart. No report state is changed.
        journal.Replace(plan.Updates, DateTimeOffset.UtcNow, null, false);
        var visible = journal.ReadAll().Single(row => (string?)row["messageId"] == message);
        Assert.AreEqual("result", (string?)visible["content"]!["text"]);

        var prompts = agent.Prompts.Count;
        await using var next = hosts.Conductor(dir, agent);
        hosts.Service = next;
        await next.StartupReportRecovery.WaitAsync(timeout);
        var expected = warm || settled ? "completed" : "uncertain";
        await LinkHarness.Until(() => next.ReportStorage.GetReport(id).Status == expected,
            "report steer reconciliation").WaitAsync(timeout);
        Assert.AreEqual(prompts, agent.Prompts.Count);
        Assert.AreEqual(0, agent.SteersCount);

        static JsonObject Input(string messageId) => new()
        {
            ["sessionUpdate"] = "user_message_chunk",
            ["messageId"] = messageId,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "result" },
        };
    }
}
