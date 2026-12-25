using System.Text.Json;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Service;
using Gorynych.Service.Ahp;
using Microsoft.AgentHostProtocol;
using AcpRequest = Gorynych.Acp.JsonRpc.JsonRpcRequest;

namespace Gorynych.Tests;

public sealed partial class AhpFaceTests
{
    // One authenticated test actor, one existing root. Persist the package's
    // action itself so restoration exercises the actual AHP serializer and reducer.
    sealed class PendingLab(string directory, InputChat chat) : AhpFaceOptions.IPendingLab
    {
        static readonly SystemTextJsonAhpSerializer Json = SystemTextJsonAhpSerializer.Default;
        internal readonly SqliteInputQueue Queue = new(Path.Combine(directory, "gorynych.db"));
        internal AhpFaceOptions Options => new() { PendingLab = this };

        public bool Save(string root, string session, ChatPendingMessageSetAction action)
        {
            if (root != chat.Root || session != chat.Session) return false;
            var old = Queue.Read(chat).SingleOrDefault(i => i.Id == action.Id);
            var kind = action.Kind == PendingMessageKind.Steering ? InputKind.Steering : InputKind.Queued;
            if (old != null && old.Kind != kind) return false;
            var envelope = Json.SerializeToElement(new StateAction(action)).GetRawText();
            return Queue.Set(chat, action.Id, "test-actor", kind, envelope, old?.Revision) != null;
        }

        public IEnumerable<ChatPendingMessageSetAction> Load(string root, string session)
        {
            if (root != chat.Root || session != chat.Session) yield break;
            var view = HostedPending.Restore(Queue, chat, "test-actor");
            foreach (var row in view.Ordered)
                if (row.Kind == InputKind.Queued || row.Revision == view.SteeringSlot)
                    yield return Decode(row.Envelope);
        }

        internal static ChatPendingMessageSetAction Decode(string envelope)
        {
            using var doc = JsonDocument.Parse(envelope);
            return Json.Deserialize<StateAction>(doc.RootElement)!.Value as ChatPendingMessageSetAction
                ?? throw new InvalidDataException("Expected a pending input action");
        }
    }

    [TestMethod]
    [DataRow("handed")]
    [DataRow("lostBeforeCommit")]
    [DataRow("upstreamUncertain")]
    [Timeout(90_000, CooperativeCancellation = true)]
    public async Task HostedQueueSurvivesFaceAndColdServiceRestart(string outcome)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = timeout.Token;
        await using var rig = await Rig.StartAsync(before: r =>
        {
            r.Kimi.Steers = r.Kimi.KeepsHistory = true;
            return Task.CompletedTask;
        });
        var id = await rig.NewPromptedAsync("kimi", "initial");
        var chat = new InputChat(id, id, "fixture");
        var uri = AhpNames.ChatUri(id);
        var lab = new PendingLab(rig.Data, chat);
        await rig.StopFaceAsync();
        await rig.StartFaceAsync(lab.Options);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Kimi.DuringPrompt = (_, _) => release.Task;
        var active = rig.PromptAsync(id, "active");
        async Task<ChatState> Subscribe(Peer peer)
        {
            await LinkHarness.Until(() => peer.ListAsync().Result.Items.Count == 1, "listed");
            await peer.SubscribeAsync(AhpNames.SessionUri(id));
            return (await peer.SubscribeAsync(uri)).State.Chat!;
        }
        void Verify(ChatState state)
        {
            Assert.AreEqual("s2", state.SteeringMessage?.Id);
            Assert.AreEqual("q1", state.QueuedMessages?.Single().Id);
            Assert.AreEqual("edited", state.QueuedMessages?.Single().Message.Text);
            CollectionAssert.AreEqual(new[] { "s1", "q1", "s2" }, lab.Queue.Read(chat).Select(i => i.Id).ToArray());
        }
        HostedInput s1;
        try
        {
            await LinkHarness.Until(() => { lock (rig.Kimi.Prompts) return rig.Kimi.Prompts.Count == 2; }, "active");
            await using (var peer = await rig.ConnectAsync())
            {
                Assert.IsNotNull((await Subscribe(peer)).ActiveTurn);
                await SetSteering(peer, uri, "s1", "same");
                foreach (var text in new[] { "draft", "edited" })
                    await peer.Client.DispatchAsync(uri, new StateAction(new ChatPendingMessageSetAction
                    {
                        Id = "q1", Kind = PendingMessageKind.Queued, Message = UserMessage(text)
                    }), null, ct);
                await SetSteering(peer, uri, "s2", "same");
                await LinkHarness.Until(() => peer.Of<ChatPendingMessageSetAction>(uri).Count() == 4, "durable echoes");
                Verify((await peer.SubscribeAsync(uri)).State.Chat!);
            }
            var first = lab.Queue.Read(chat).First();
            s1 = lab.Queue.TryClaim(chat, first.Revision, InputKind.Steering)!;
            var blocks = AhpFace.Blocks(PendingLab.Decode(s1.Envelope).Message);
            if (outcome == "upstreamUncertain")
                rig.Kimi.OnSteer = (_, _) => Task.FromException<JsonNode?>(new Gorynych.Acp.JsonRpc.JsonRpcException(
                    Gorynych.Acp.JsonRpc.JsonRpcException.InternalError, "Adapter lost the reply"));
            var result = await rig.Service.InsertMessageAsync(new Conductor.InsertRequest(id,
                blocks.Select(b => AcpJson.FromNode<ContentBlock>(b!)!).ToList(), s1.Claim!.ServiceMessageId,
                new Conductor.RuntimeInsertOrigin(), Conductor.InsertIdleBehavior.PromptRequired), ct);
            Assert.AreEqual(outcome == "upstreamUncertain" ? Conductor.InsertOutcome.Uncertain :
                Conductor.InsertOutcome.Injected, result.Outcome);
            Assert.AreEqual(s1.Claim.ServiceMessageId, result.MessageId);
            // Simulate the crash boundary after Runtime succeeds but before Coordination commits the reply.
            if (outcome == "handed") Assert.IsTrue(lab.Queue.Handed(chat, s1.Claim.Attempt));
            await rig.StopFaceAsync();
            lab = new PendingLab(rig.Data, chat);
            await rig.StartFaceAsync(lab.Options);
            await using var warm = await rig.ConnectAsync("warm");
            var snapshot = await Subscribe(warm);
            Assert.IsNotNull(snapshot.ActiveTurn);
            Verify(snapshot);
        }
        finally
        {
            release.TrySetResult();
            await active;
        }
        rig.Kimi.DuringPrompt = null;
        await rig.StopFaceAsync();
        await rig.Zed.DisposeAsync();
        await rig.Service.DisposeAsync();
        var copy = ClientV2FaceTests.CopyColdRuntime(rig.Data, capture: false, journal: false, expectReceipts: false);
        rig.Service = new Conductor(new ConductorOptions { DataDirectory = copy, ServiceId = "ahp-test" },
            [rig.Claude.Adapter, rig.Kimi.Adapter]);
        rig.Zed = await TestClient.ConnectAsync(rig.Service, "zed");
        lab = new PendingLab(copy, chat);
        Assert.IsEmpty(rig.Service.Feed(id).Journal.ReadModel());
        await rig.StartFaceAsync(lab.Options);
        await using var cold = await rig.ConnectAsync("cold");
        var restored = await Subscribe(cold);
        Assert.IsNull(restored.ActiveTurn);
        Verify(restored);
        var saved = lab.Queue.Read(chat);
        Assert.AreEqual(outcome == "handed" ? InputState.Handed : InputState.Claimed, saved[0].State);
        Assert.AreEqual(s1.Claim, saved[0].Claim);
        Assert.IsNull(lab.Queue.TryClaim(chat, s1.Revision, InputKind.Steering));
        Assert.IsNull(lab.Queue.TryClaim(chat, saved[2].Revision, InputKind.Queued));
        lock (rig.Kimi.Prompts) Assert.AreEqual(2, rig.Kimi.Prompts.Count);

        // Simulate a crash after dismissal committed and before any client
        // removal notification. The full list and legacy mirror agree on resume.
        var viewBefore = HostedPending.Restore(lab.Queue, chat, "test-actor");
        var dismiss = viewBefore.Ordered.Single(i => i.Id == "s1").Confirmation!;
        Assert.IsTrue(dismiss.Confirm(lab.Queue, chat, "test-actor"));
        await rig.StopFaceAsync();
        lab = new PendingLab(copy, chat);
        await rig.StartFaceAsync(lab.Options);
        await using var reconnected = await rig.ConnectAsync("after-dismissal");
        var after = await Subscribe(reconnected);
        Assert.AreEqual("s2", after.SteeringMessage?.Id);
        Assert.AreEqual("edited", after.QueuedMessages?.Single().Message.Text);
        var visible = HostedPending.Restore(lab.Queue, chat, "test-actor").Ordered;
        CollectionAssert.AreEqual(new[] { "q1", "s2" }, visible.Select(i => i.Id).ToArray());
        var hidden = lab.Queue.Read(chat, true).Single(i => i.Id == "s1");
        Assert.IsTrue(hidden.Dismissed);
        Assert.AreEqual(saved[0].State, hidden.State);
        Assert.AreEqual("", hidden.Envelope);
        Assert.IsNull(lab.Queue.TryClaim(chat, s1.Revision, InputKind.Steering));

        // Only a deliberate scheduler action can start work, through the same
        // Conductor entry as the attached face, with the reserved message ID.
        var q = lab.Queue.TryClaim(chat, saved[1].Revision, InputKind.Queued)!;
        var turnId = "queued-" + q.Claim!.ServiceMessageId;
        var request = new AcpRequest(JsonValue.Create(77)!, AcpMethods.Agent.SessionPrompt, new JsonObject
        {
            ["sessionId"] = id, ["prompt"] = AhpFace.Blocks(PendingLab.Decode(q.Envelope).Message),
            ["_meta"] = new JsonObject { [GorynychProtocol.MetaPromptId] = turnId }
        });
        var handed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Service.PromptAsync(rig.Service.Feed(id).Clients().Single(), request, ct, q.Claim.ServiceMessageId, handed);
        await handed.Task.WaitAsync(ct);
        Assert.IsTrue(rig.Service.Feed(id).Journal.ReadModel().Any(row =>
            (string?)row["messageId"] == q.Claim.ServiceMessageId && (string?)row["content"]?["text"] == "edited" &&
            (string?)row["_meta"]?[GorynychProtocol.MetaPromptId] == turnId));
        Assert.IsTrue(lab.Queue.Handed(chat, q.Claim.Attempt));
        Assert.AreEqual(2, lab.Queue.Read(chat).Length);
        Assert.AreEqual(saved[0].State, lab.Queue.Read(chat, true).Single(i => i.Id == "s1").State);
        Assert.IsTrue(lab.Queue.StartedQueuedTurn(chat, q.Claim.Attempt, q.Id, turnId));
        // A later prompt, reply and idle are all real. None proves s1 consumption.
        var remaining = lab.Queue.Read(chat);
        Assert.AreEqual(saved[2], remaining.Single());
        Assert.AreEqual(new InputProof(InputProofKind.QueuedTurn, turnId),
            lab.Queue.Read(chat, receipts: true).Single(i => i.Id == "q1").Proof);

        // Only this positive control is synthetic. No ACP update above carries it.
        Assert.IsTrue(lab.Queue.ProviderConsumed(chat, s1.Claim.Attempt, s1.Claim.ServiceMessageId, "fixture-event"));
        await rig.StopFaceAsync();
        lab = new PendingLab(copy, chat);
        await rig.StartFaceAsync(lab.Options);
        await using var settled = await rig.ConnectAsync("settled");
        var view = await Subscribe(settled);
        Assert.AreEqual("s2", view.SteeringMessage?.Id);
        Assert.IsFalse(view.QueuedMessages?.Any() == true);
        Assert.AreEqual(saved[2], lab.Queue.Read(chat).Single());
        Assert.IsTrue(dismiss.Confirm(lab.Queue, chat, "test-actor"));
        Assert.IsTrue(lab.Queue.Read(chat, true).Single(i => i.Id == "s1").Dismissed);
        Assert.AreEqual(new InputProof(InputProofKind.ProviderConsumption, "fixture-event"),
            lab.Queue.Read(chat, receipts: true).Single(i => i.Id == "s1").Proof);
        Assert.IsNull(lab.Queue.TryClaim(chat, q.Revision, InputKind.Queued));
        lock (rig.Kimi.Prompts)
            CollectionAssert.AreEqual(new[] { "initial", "active", "edited" }, rig.Kimi.Prompts.Select(p => p.Text).ToArray());
        lock (rig.Kimi.SteeringCalls)
        {
            var sent = rig.Kimi.SteeringCalls.Single();
            Assert.AreEqual(s1.Claim.ServiceMessageId, (string?)sent.Meta?[GorynychProtocol.MetaMessageId]);
            Assert.AreEqual("same", sent.Text);
            Assert.AreEqual("promptRequired", (string?)sent.Meta?["steering"]?["idleBehavior"]);
        }
    }
}
