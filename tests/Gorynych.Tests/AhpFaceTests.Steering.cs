using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service.Ahp;
using Microsoft.AgentHostProtocol;
using AcpJsonRpcRequest = Gorynych.Acp.JsonRpc.JsonRpcRequest;

namespace Gorynych.Tests;

/// <summary>Steering messages (docs/steering.md, docs/ahp-face.md Prompts): a steer into the running turn where its agent takes one.</summary>
public sealed partial class AhpFaceTests
{
    static Task SetSteering(Peer vscode, string chatUri, string id, string text) =>
        vscode.Client.DispatchAsync(chatUri, new StateAction(new ChatPendingMessageSetAction
        {
            Kind = PendingMessageKind.Steering, Id = id, Message = UserMessage(text),
        }), null, CancellationToken.None);

    static string SteerText(AcpJsonRpcRequest req) => (string?)req.Params?["prompt"]?[0]?["text"] ?? "";

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ASteeringMessage_WhileATurnRuns_IsSentAsASteer_AndBecomesItsOwnTurn()
    {
        await using var rig = await Rig.StartAsync(before: r => { r.Claude.Steers = true; return Task.CompletedTask; });
        await using var vscode = await rig.ConnectAsync();
        var (_, chatUri, id) = await CreateAsync(rig, vscode, "claude");
        var during = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.Answer = null;
        rig.Claude.DuringPrompt = async (agent, sid) =>
        {
            await agent.Update(sid, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "Before steer" }, MessageId = "m1" });
            await during.Task;
            await agent.Update(sid, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "After steer" }, MessageId = "m2" });
        };

        await Send(vscode, chatUri, "t1", "Do the work");
        await LinkHarness.Until(() => { lock (rig.Claude.Prompts) return rig.Claude.Prompts.Count == 1; }, "the turn runs");
        await LinkHarness.Until(() => vscode.Of<ChatResponsePartAction>(chatUri).Any(), "the first part is shown");

        await SetSteering(vscode, chatUri, "s1", "Change course");
        await LinkHarness.Until(() => { lock (rig.Claude.SteeringCalls) return rig.Claude.SteeringCalls.Count == 1; }, "the steer reached the agent");
        (string SessionId, string Text, JsonNode? Meta) steer;
        lock (rig.Claude.SteeringCalls) steer = rig.Claude.SteeringCalls.Single();
        Assert.AreEqual(id, steer.SessionId);
        Assert.AreEqual("Change course", steer.Text);
        Assert.AreEqual("promptRequired", (string?)steer.Meta?["steering"]?["idleBehavior"]);
        Assert.AreEqual("t1", (string?)steer.Meta?[GorynychProtocol.MetaPromptId]);

        // Injected: the pending bubble leaves, the running turn completes and the message opens its own turn.
        await LinkHarness.Until(() => vscode.Of<ChatTurnStartedAction>(chatUri).Any(a => a.TurnId == "s1"), "the steer opened its turn");
        var actions = vscode.Actions(chatUri).ToList();
        var removedIndex = actions.FindIndex(a => a.Action.Value is ChatPendingMessageRemovedAction r && r.Id == "s1" && r.Kind == PendingMessageKind.Steering);
        var completedIndex = actions.FindIndex(a => a.Action.Value is ChatTurnCompleteAction c && c.TurnId == "t1");
        var startedIndex = actions.FindIndex(a => a.Action.Value is ChatTurnStartedAction s && s.TurnId == "s1");
        Assert.IsTrue(removedIndex >= 0, "pendingMessageRemoved kind steering");
        Assert.IsNull(actions[removedIndex].Origin, "server-originated (VS Code shows the message inside the running turn only then)");
        Assert.IsTrue(completedIndex >= 0 && startedIndex >= 0);
        Assert.IsTrue(removedIndex < startedIndex && completedIndex < startedIndex, "the old turn ends and the pending message leaves before the new turn opens");
        var started = (ChatTurnStartedAction)actions[startedIndex].Action.Value!;
        Assert.AreEqual("s1", started.QueuedMessageId);
        Assert.AreEqual("Change course", started.Message.Text);

        during.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "s1"), "the steer turn ended");

        var state = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.IsNull(state.SteeringMessage);
        Assert.AreEqual(2, state.Turns.Count);
        Assert.AreEqual("t1", state.Turns[0].Id);
        Assert.AreEqual(TurnState.Complete, state.Turns[0].State);
        Assert.AreEqual("Before steer", ((MarkdownResponsePart)state.Turns[0].ResponseParts.Single().Value!).Content);
        Assert.AreEqual("s1", state.Turns[1].Id);
        Assert.AreEqual(TurnState.Complete, state.Turns[1].State);
        Assert.AreEqual("Change course", state.Turns[1].Message.Text);
        Assert.AreEqual("After steer", ((MarkdownResponsePart)state.Turns[1].ResponseParts.Single().Value!).Content);
        lock (rig.Claude.Prompts)
        {
            Assert.AreEqual(1, rig.Claude.Prompts.Count);
            Assert.AreEqual("Do the work", rig.Claude.Prompts[0].Text, "the steer never ran as a second prompt");
        }
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ASteeringMessage_InAChildsChat_IsSentToTheChildsOwnSession()
    {
        string parent = "", child = "";
        await using var rig = await Rig.StartAsync(before: async r =>
        {
            r.Claude.Steers = true;
            r.Kimi.Steers = true;
            parent = await r.NewPromptedAsync("claude", "Coordinate");
            child = await r.NewPromptedAsync("kimi", "Do the part");
            Adopt(r.Service, child, parent);
        });
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "the tree is one session");
        var childChat = AhpNames.ChatUri(child);
        await vscode.SubscribeAsync(childChat);
        var during = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Kimi.Answer = null;
        rig.Kimi.DuringPrompt = async (agent, sid) =>
        {
            await agent.Update(sid, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "Child working" }, MessageId = "m1" });
            await during.Task;
            await agent.Update(sid, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "Child after steer" }, MessageId = "m2" });
        };

        await Send(vscode, childChat, "t1", "Child task");
        await LinkHarness.Until(() => { lock (rig.Kimi.Prompts) return rig.Kimi.Prompts.Any(p => p.SessionId == child && p.Text == "Child task"); }, "the child's turn runs");
        await LinkHarness.Until(() => vscode.Of<ChatResponsePartAction>(childChat).Any(), "a part is shown");
        await SetSteering(vscode, childChat, "s1", "Child steer");
        await LinkHarness.Until(() => { lock (rig.Kimi.SteeringCalls) return rig.Kimi.SteeringCalls.Count == 1; }, "the steer reached the child's agent");
        (string SessionId, string Text, JsonNode? Meta) steer;
        lock (rig.Kimi.SteeringCalls) steer = rig.Kimi.SteeringCalls.Single();
        Assert.AreEqual(child, steer.SessionId, "the child's own session, not its root's");
        Assert.AreEqual("Child steer", steer.Text);
        Assert.AreEqual("t1", (string?)steer.Meta?[GorynychProtocol.MetaPromptId]);
        lock (rig.Claude.SteeringCalls) Assert.AreEqual(0, rig.Claude.SteeringCalls.Count, "the root's agent took no steer");

        await LinkHarness.Until(() => vscode.Of<ChatTurnStartedAction>(childChat).Any(a => a.TurnId == "s1"), "the steer opened its turn in the child's chat");
        during.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(childChat).Any(a => a.TurnId == "s1"), "the steer turn ended");

        var state = (await vscode.SubscribeAsync(childChat)).State.Chat!;
        Assert.IsNull(state.SteeringMessage);
        Assert.AreEqual(3, state.Turns.Count, "the child's own turn, the prompted turn and the steer's");
        Assert.AreEqual("s1", state.Turns[2].Id);
        Assert.AreEqual("Child steer", state.Turns[2].Message.Text);
        lock (rig.Kimi.Prompts)
        {
            CollectionAssert.AreEqual(new[] { "Do the part", "Child task" }, rig.Kimi.Prompts.Where(p => p.SessionId == child).Select(p => p.Text).ToArray(),
                "the steer never ran as a second prompt in the child's session");
        }
        lock (rig.Claude.Prompts) Assert.AreEqual(1, rig.Claude.Prompts.Count(p => p.SessionId == parent));
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ASteeringMessage_WithAnAgentThatCannotSteer_WaitsForTheTurnEnd()
    {
        await using var rig = await Rig.StartAsync();
        await using var vscode = await rig.ConnectAsync();
        var (_, chatUri, _) = await CreateAsync(rig, vscode, "claude");
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.DuringPrompt = async (_, _) =>
        {
            int count;
            lock (rig.Claude.Prompts) count = rig.Claude.Prompts.Count;
            if (count == 1) await first.Task;
        };

        await Send(vscode, chatUri, "t1", "Do the work");
        await LinkHarness.Until(() => { lock (rig.Claude.Prompts) return rig.Claude.Prompts.Count == 1; }, "the turn runs");
        await SetSteering(vscode, chatUri, "s1", "Change course");
        await LinkHarness.Until(() => vscode.Of<ChatPendingMessageSetAction>(chatUri).Any(a => a.Id == "s1"), "the steering message is shown as pending");
        await Task.Delay(150);
        lock (rig.Claude.SteeringCalls) Assert.AreEqual(0, rig.Claude.SteeringCalls.Count, "no steer is tried");
        lock (rig.Claude.Prompts) Assert.AreEqual(1, rig.Claude.Prompts.Count, "it waits for the turn's end");

        first.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "s1"), "it then ran as its own turn");
        lock (rig.Claude.Prompts)
        {
            Assert.AreEqual(2, rig.Claude.Prompts.Count);
            Assert.AreEqual("Change course", rig.Claude.Prompts[1].Text);
        }
        var state = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.IsNull(state.SteeringMessage);
        Assert.AreEqual(2, state.Turns.Count);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task APromptRequiredSteer_IsStartedOnceAsTheNextTurn()
    {
        await using var rig = await Rig.StartAsync(before: r => { r.Claude.Steers = true; return Task.CompletedTask; });
        await using var vscode = await rig.ConnectAsync();
        var (_, chatUri, _) = await CreateAsync(rig, vscode, "claude");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.Answer = null;
        rig.Claude.OnSteer = (_, _) =>
        {
            asked.TrySetResult();
            return Task.FromResult<JsonNode?>(AcpSteering.PromptRequiredResult());
        };
        rig.Claude.DuringPrompt = async (_, _) =>
        {
            string text;
            lock (rig.Claude.Prompts) text = rig.Claude.Prompts[^1].Text;
            if (text == "Do the work") await asked.Task;
        };

        await Send(vscode, chatUri, "t1", "Do the work");
        await LinkHarness.Until(() => { lock (rig.Claude.Prompts) return rig.Claude.Prompts.Count == 1; }, "the turn runs");
        await SetSteering(vscode, chatUri, "s1", "Change course");
        await asked.Task.WaitAsync(Wait);
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "t1"), "the first turn ended");
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "s1"), "the steer ran as the next turn");
        await Task.Delay(150);

        lock (rig.Claude.Prompts)
            CollectionAssert.AreEqual(new[] { "Do the work", "Change course" }, rig.Claude.Prompts.Select(p => p.Text).ToArray(), "exactly one next turn");
        lock (rig.Claude.SteeringCalls) Assert.AreEqual(1, rig.Claude.SteeringCalls.Count);
        var state = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.IsNull(state.SteeringMessage);
        Assert.AreEqual(2, state.Turns.Count);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ATurnNotSteerableRefusal_KeepsTheMessageForTheNextTurn()
    {
        await using var rig = await Rig.StartAsync(before: r => { r.Claude.Steers = true; return Task.CompletedTask; });
        await using var vscode = await rig.ConnectAsync();
        var (_, chatUri, _) = await CreateAsync(rig, vscode, "claude");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.Answer = null;
        rig.Claude.OnSteer = (_, _) =>
        {
            asked.TrySetResult();
            return Task.FromException<JsonNode?>(AcpSteering.Refused("turnNotSteerable", "This turn takes no steer."));
        };
        rig.Claude.DuringPrompt = async (_, _) =>
        {
            string text;
            lock (rig.Claude.Prompts) text = rig.Claude.Prompts[^1].Text;
            if (text == "Do the work") await asked.Task;
        };

        await Send(vscode, chatUri, "t1", "Do the work");
        await LinkHarness.Until(() => { lock (rig.Claude.Prompts) return rig.Claude.Prompts.Count == 1; }, "the turn runs");
        await SetSteering(vscode, chatUri, "s1", "Change course");
        await asked.Task.WaitAsync(Wait);
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "s1"), "the refused steer ran at the turn's end");

        lock (rig.Claude.Prompts)
            CollectionAssert.AreEqual(new[] { "Do the work", "Change course" }, rig.Claude.Prompts.Select(p => p.Text).ToArray());
        lock (rig.Claude.SteeringCalls) Assert.AreEqual(1, rig.Claude.SteeringCalls.Count, "not told again");
        var state = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.IsNull(state.SteeringMessage);
        Assert.AreEqual(2, state.Turns.Count);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ANotSupportedRefusal_KeepsTheMessage_AndTurnsSteeringOffForThatChat()
    {
        await using var rig = await Rig.StartAsync(before: r => { r.Claude.Steers = true; return Task.CompletedTask; });
        await using var vscode = await rig.ConnectAsync();
        var (_, chatUri, _) = await CreateAsync(rig, vscode, "claude");
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.Answer = null;
        rig.Claude.OnSteer = (_, _) =>
        {
            asked.TrySetResult();
            return Task.FromException<JsonNode?>(AcpSteering.Refused("notSupported", "This session's agent does not steer."));
        };
        rig.Claude.DuringPrompt = async (_, _) =>
        {
            string text;
            lock (rig.Claude.Prompts) text = rig.Claude.Prompts[^1].Text;
            if (text == "One") await asked.Task;
            else if (text == "Two") await releaseTwo.Task;
        };

        await Send(vscode, chatUri, "t1", "One");
        await LinkHarness.Until(() => { lock (rig.Claude.Prompts) return rig.Claude.Prompts.Count == 1; }, "the first turn runs");
        await SetSteering(vscode, chatUri, "s1", "Steer one");
        await asked.Task.WaitAsync(Wait);
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "s1"), "the unsupported steer ran at the turn's end");

        // The chat now knows its agent does not steer: a later steering message waits for its turn's end without a try.
        await Send(vscode, chatUri, "t2", "Two");
        await LinkHarness.Until(() => { lock (rig.Claude.Prompts) return rig.Claude.Prompts.Any(p => p.Text == "Two"); }, "the second turn runs");
        await SetSteering(vscode, chatUri, "s2", "Steer two");
        await LinkHarness.Until(() => vscode.Of<ChatPendingMessageSetAction>(chatUri).Any(a => a.Id == "s2"), "the second steering message is pending");
        await Task.Delay(150);
        lock (rig.Claude.SteeringCalls) Assert.AreEqual(1, rig.Claude.SteeringCalls.Count, "not tried again");
        lock (rig.Claude.Prompts) Assert.IsFalse(rig.Claude.Prompts.Any(p => p.Text == "Steer two"), "it waits");
        releaseTwo.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "s2"), "the second steering message ran at the turn's end");

        lock (rig.Claude.Prompts)
            CollectionAssert.AreEqual(new[] { "One", "Steer one", "Two", "Steer two" }, rig.Claude.Prompts.Select(p => p.Text).ToArray());
        var state = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.IsNull(state.SteeringMessage);
        Assert.AreEqual(4, state.Turns.Count);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AReplacementSteeringMessage_IsNotRemovedOrSubmitted_ByTheFirstSteersResult()
    {
        await using var rig = await Rig.StartAsync(before: r => { r.Claude.Steers = true; return Task.CompletedTask; });
        await using var vscode = await rig.ConnectAsync();
        var (_, chatUri, _) = await CreateAsync(rig, vscode, "claude");
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var during = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.Answer = null;
        rig.Claude.OnSteer = async (_, req) =>
        {
            var text = SteerText(req);
            await (text == "First" ? releaseFirst : releaseSecond).Task;
            return AcpSteering.Result(AcpSteering.Injected);
        };
        rig.Claude.DuringPrompt = (_, _) => during.Task;

        await Send(vscode, chatUri, "t1", "Do the work");
        await LinkHarness.Until(() => { lock (rig.Claude.Prompts) return rig.Claude.Prompts.Count == 1; }, "the turn runs");
        await SetSteering(vscode, chatUri, "s1", "First");
        await LinkHarness.Until(() => { lock (rig.Claude.SteeringCalls) return rig.Claude.SteeringCalls.Count == 1; }, "the first steer reached the agent");
        await SetSteering(vscode, chatUri, "s2", "Second");
        await LinkHarness.Until(() => { lock (rig.Claude.SteeringCalls) return rig.Claude.SteeringCalls.Count == 2; }, "the replacement steer reached the agent");

        // The first steer is injected while it is no longer the pending steering message: it opens its turn and s2 stays pending.
        releaseFirst.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnStartedAction>(chatUri).Any(a => a.TurnId == "s1"), "the first steer opened its turn");
        var between = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.AreEqual("s2", between.SteeringMessage?.Id, "the replacement is still waiting");
        Assert.AreEqual("First", between.ActiveTurn!.Message.Text);

        releaseSecond.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnStartedAction>(chatUri).Any(a => a.TurnId == "s2"), "the second steer opened its turn");
        var second = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.IsNull(second.SteeringMessage);
        Assert.AreEqual("Second", second.ActiveTurn!.Message.Text);
        Assert.AreEqual("s1", second.Turns[1].Id);

        during.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "s2"), "the second steer's turn ended");
        var state = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.AreEqual(3, state.Turns.Count);
        Assert.IsTrue(state.Turns.All(t => t.State == TurnState.Complete));
        Assert.AreEqual("First", state.Turns[1].Message.Text);
        Assert.AreEqual("Second", state.Turns[2].Message.Text);
        lock (rig.Claude.Prompts) Assert.AreEqual(1, rig.Claude.Prompts.Count, "neither steer ran as a prompt");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task RemovingAnInFlightSteeringMessage_IsRefused()
    {
        await using var rig = await Rig.StartAsync(before: r => { r.Claude.Steers = true; return Task.CompletedTask; });
        await using var vscode = await rig.ConnectAsync();
        var (_, chatUri, _) = await CreateAsync(rig, vscode, "claude");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var during = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.Answer = null;
        rig.Claude.OnSteer = async (_, _) =>
        {
            await release.Task;
            return AcpSteering.Result(AcpSteering.Injected);
        };
        rig.Claude.DuringPrompt = (_, _) => during.Task;

        await Send(vscode, chatUri, "t1", "Do the work");
        await LinkHarness.Until(() => { lock (rig.Claude.Prompts) return rig.Claude.Prompts.Count == 1; }, "the turn runs");
        await SetSteering(vscode, chatUri, "s1", "Change course");
        await LinkHarness.Until(() => { lock (rig.Claude.SteeringCalls) return rig.Claude.SteeringCalls.Count == 1; }, "the steer is in flight");

        await vscode.Client.DispatchAsync(chatUri, new StateAction(new ChatPendingMessageRemovedAction
        {
            Kind = PendingMessageKind.Steering, Id = "s1",
        }), null, CancellationToken.None);
        await LinkHarness.Until(() => vscode.Actions(chatUri).Any(a =>
            a.Action.Value is ChatPendingMessageRemovedAction r && r.Id == "s1" && a.Origin is not null && a.RejectionReason is not null), "the removal is refused");
        var refused = vscode.Actions(chatUri).First(a => a.Action.Value is ChatPendingMessageRemovedAction { Id: "s1" } && a.Origin is not null);
        Assert.AreEqual("The message is being delivered to the running turn", refused.RejectionReason);
        Assert.AreEqual("s1", (await vscode.SubscribeAsync(chatUri)).State.Chat!.SteeringMessage?.Id, "it is still pending");

        release.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnStartedAction>(chatUri).Any(a => a.TurnId == "s1"), "the accepted steer opened its turn");
        during.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "s1"), "the steer turn ended");
        var state = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.IsNull(state.SteeringMessage);
        Assert.AreEqual(2, state.Turns.Count);
        lock (rig.Claude.Prompts) Assert.AreEqual(1, rig.Claude.Prompts.Count);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AnUncertainSteer_LeavesThePendingMessageOut_ShowsANotice_AndIsNotSubmittedAgain()
    {
        await using var rig = await Rig.StartAsync(before: r => { r.Claude.Steers = true; return Task.CompletedTask; });
        await using var vscode = await rig.ConnectAsync();
        var (_, chatUri, _) = await CreateAsync(rig, vscode, "claude");
        var during = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.Answer = null;
        rig.Claude.OnSteer = (_, _) => Task.FromException<JsonNode?>(new JsonRpcException(JsonRpcException.InternalError, "The steering result is unknown: the response was lost."));
        rig.Claude.DuringPrompt = (_, _) => during.Task;

        await Send(vscode, chatUri, "t1", "Do the work");
        await LinkHarness.Until(() => { lock (rig.Claude.Prompts) return rig.Claude.Prompts.Count == 1; }, "the turn runs");
        await SetSteering(vscode, chatUri, "s1", "Change course");
        await LinkHarness.Until(() => vscode.Of<ChatResponsePartAction>(chatUri).Any(a => a.Part.Value is SystemNotificationResponsePart), "the unknown result is shown in the turn");
        await LinkHarness.Until(() => vscode.Of<ChatPendingMessageRemovedAction>(chatUri).Any(a => a.Kind == PendingMessageKind.Steering && a.Id == "s1"), "the pending steering message left");
        var notice = (SystemNotificationResponsePart)vscode.Of<ChatResponsePartAction>(chatUri).Last(a => a.Part.Value is SystemNotificationResponsePart).Part.Value!;
        var noticeJson = SystemTextJsonAhpSerializer.Default.SerializeToElement(notice).GetRawText();
        StringAssert.Contains(noticeJson, "unknown");
        StringAssert.Contains(noticeJson, "may not have reached the agent");
        Assert.IsNull((await vscode.SubscribeAsync(chatUri)).State.Chat!.SteeringMessage);

        during.TrySetResult();
        await LinkHarness.Until(() => vscode.Of<ChatTurnCompleteAction>(chatUri).Any(a => a.TurnId == "t1"), "the turn ended");
        await Task.Delay(150);
        lock (rig.Claude.Prompts) Assert.AreEqual(1, rig.Claude.Prompts.Count, "never automatically submitted again");
        lock (rig.Claude.SteeringCalls) Assert.AreEqual(1, rig.Claude.SteeringCalls.Count, "never resent");
        var state = (await vscode.SubscribeAsync(chatUri)).State.Chat!;
        Assert.AreEqual(1, state.Turns.Count);
        Assert.AreEqual(TurnState.Complete, state.Turns[0].State);
    }
}
