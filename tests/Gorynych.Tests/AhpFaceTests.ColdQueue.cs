using Gorynych.Service.Ahp;
using Microsoft.AgentHostProtocol;

namespace Gorynych.Tests;

public sealed partial class AhpFaceTests
{
    // Characterize the 1.0 facade boundary. The original turn belongs to a
    // different client, so replacing the face cannot discard its producer.
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task PendingInputAcrossFaceReplacement()
    {
        await using var rig = await Rig.StartAsync();
        rig.Kimi.Steers = false;
        var id = await rig.NewPromptedAsync("kimi", "initial");
        var chat = AhpNames.ChatUri(id);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int turns = 0;
        rig.Kimi.DuringPrompt = (_, _) => Interlocked.Increment(ref turns) == 1 ? release.Task : Task.CompletedTask;
        var running = rig.PromptAsync(id, "active");
        try
        {
            await LinkHarness.Until(() => Volatile.Read(ref turns) == 1, "active turn");
            await using (var client = await rig.ConnectAsync())
            {
                await LinkHarness.Until(() => client.ListAsync().Result.Items.Count == 1, "listed");
                await client.SubscribeAsync(AhpNames.SessionUri(id));
                Assert.IsNotNull((await client.SubscribeAsync(chat)).State.Chat!.ActiveTurn);
                await SetSteering(client, chat, "s1", "same");
                foreach (var text in new[] { "draft", "edited" })
                    await client.Client.DispatchAsync(chat, new StateAction(new ChatPendingMessageSetAction
                    {
                        Id = "q1", Kind = PendingMessageKind.Queued, Message = UserMessage(text)
                    }), null, CancellationToken.None);
                await SetSteering(client, chat, "s2", "same");
                await LinkHarness.Until(() => client.Of<ChatPendingMessageSetAction>(chat).Count() == 4, "pending updates");
                var before = (await client.SubscribeAsync(chat)).State.Chat!;
                Assert.AreEqual("s2", before.SteeringMessage?.Id);
                Assert.AreEqual("q1", before.QueuedMessages?.Single().Id);
                Assert.AreEqual("edited", before.QueuedMessages?.Single().Message.Text);
            }

            await using (var observer = await rig.ConnectAsync("observer"))
            {
                await observer.SubscribeAsync(AhpNames.SessionUri(id));
                var warm = (await observer.SubscribeAsync(chat)).State.Chat!;
                Assert.AreEqual("s2", warm.SteeringMessage?.Id);
                Assert.AreEqual("edited", warm.QueuedMessages?.Single().Message.Text);
            }
            await rig.StopFaceAsync();
            await rig.StartFaceAsync();
            await using var after = await rig.ConnectAsync("after");
            await LinkHarness.Until(() => after.ListAsync().Result.Items.Count == 1, "listed again");
            await after.SubscribeAsync(AhpNames.SessionUri(id));
            var cold = (await after.SubscribeAsync(chat)).State.Chat!;
            Assert.IsNotNull(cold.ActiveTurn);
            Assert.IsNull(cold.SteeringMessage);
            Assert.IsFalse(cold.QueuedMessages?.Any() == true);
            Assert.AreEqual(1, Volatile.Read(ref turns));
        }
        finally
        {
            release.TrySetResult();
            await running;
        }
    }
}
