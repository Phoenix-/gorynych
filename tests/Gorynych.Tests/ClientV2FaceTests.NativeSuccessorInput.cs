using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    static SessionFeed NewSuccessorFeed() =>
        new(Session, new SessionJournal(Path.Combine(TestDirs.New(), "successor"), 32));

    [TestMethod]
    [DataRow("prompt")]
    [DataRow("steer")]
    [DataRow("service")]
    [DataRow("receipt")]
    public async Task NativeSuccessorInputSurvivesUntrackedImport(string kind)
    {
        var feed = NewSuccessorFeed();
        // Historical user text can be identical to a new local submission.
        feed.BeginReplay(16, all: true);
        Assert.IsTrue(feed.CollectReplay(UserChunk("old", "same")));
        await feed.AppendHistoryAsync(feed.EndReplay().Updates);
        Assert.IsFalse(feed.HasSuccessorInput);
        var row = UserChunk("new", "same");
        switch (kind)
        {
            case "prompt":
                await feed.PublishV2PromptAsync([row], () => { }, new(), () => false, CancellationToken.None);
                break;
            case "steer":
                var result = await feed.PublishSteeredAsync([row], "new", null, null, () => { },
                    new(JournalUpdateFormat.InsertionEvidence.Response, null));
                Assert.IsNotNull(result.Position);
                break;
            case "service":
                await feed.PublishAsync(row, null, () => { }, serviceInput: true);
                break;
            case "receipt":
                feed.NativeReceiptChanged();
                break;
        }
        Assert.IsTrue(feed.HasSuccessorInput);
        await feed.ReplaceHistoryAsync([UserChunk("old", "same")], DateTimeOffset.UtcNow, null, false);
        Assert.IsTrue(feed.HasSuccessorInput);
        Assert.IsFalse(NewSuccessorFeed().HasSuccessorInput);
    }

    [TestMethod]
    public async Task NativeSuccessorInputDistinguishesFailedAdmissionFromCommittedInput()
    {
        var feed = NewSuccessorFeed();
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => feed.PublishV2PromptAsync(
            [UserChunk("cancelled", "same")], () => { }, new(), () => true, CancellationToken.None));
        Assert.IsFalse(feed.HasSuccessorInput);
        await Assert.ThrowsExactlyAsync<IOException>(() => feed.PublishV2PromptAsync(
            [UserChunk("committed", "same")], () => throw new IOException("after append"),
            new(), () => false, CancellationToken.None));
        Assert.IsTrue(feed.HasSuccessorInput);
    }

    [TestMethod]
    public async Task NativeResumeAcceptanceDoesNotRestartPublication()
    {
        var ingress = new NativeIngress(64, 65536, trackPublication: true);
        var feed = NewSuccessorFeed();
        var route = new object();
        NativeSessionUpdate State() => new(Session, null, new JsonObject
        {
            ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray()
        });
        ingress.Created(Session, ingress.BeforeNew());
        var opening = ingress.Append(State());
        Assert.IsNotNull(opening);
        await feed.ObserveNativeInputAsync(new NativePublication(route, opening), null, null);
        Assert.AreEqual(opening.Next, feed.PublishedOn(route));

        var accept = ingress.BeginReplay(Session);
        var history = UserChunk("old", "same");
        Assert.IsNull(ingress.Append(new(Session, null, history) { History = true }));
        Assert.IsNull(ingress.Append(new(Session, null, new JsonObject { ["sessionUpdate"] = "replay_complete" })));
        Assert.IsNull(ingress.Append(State()));
        accept();
        Assert.IsNotNull(ingress.ReadReplay(Session));
        Assert.IsNull(ingress.Append(State()));

        feed.BeginReplay(16, all: true);
        Assert.IsTrue(feed.CollectReplay(history));
        await feed.AppendHistoryAsync(feed.EndReplay().Updates);
        Assert.IsNull(feed.PublishedOn(route));
        Assert.IsFalse(feed.HasSuccessorInput);
        Assert.IsFalse(await feed.ArmDialogueAsync(route, ingress.ConnectionId, CancellationToken.None));
    }
}
