using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Service;
using Gorynych.Service.Ahp;
using Microsoft.AgentHostProtocol;
using AcpToolCallStatus = Gorynych.Acp.ToolCallStatus;

namespace Gorynych.Tests;

/// <summary>The session tree as AHP chats (docs/ahp-face.md, "Children"): tool origins, spawn cards, prompts in child chats.</summary>
public sealed partial class AhpFaceTests
{
    static void Adopt(Conductor service, string child, string parent, DateTimeOffset? createdAt = null) =>
        service.Store.Update(child, service.Store.Get(child)!.Agent, r =>
        {
            r.ParentSessionId = parent;
            if (createdAt is { } at) r.CreatedAt = at;
        });

    static bool HasCard(ChatState chat, string toolCallId)
    {
        var parts = chat.Turns.SelectMany(t => t.ResponseParts).ToList();
        if (chat.ActiveTurn is { } active) parts.AddRange(active.ResponseParts);
        return parts.Select(p => p.Value).OfType<ToolCallResponsePart>().Select(p => p.ToolCall.Value)
            .OfType<ToolCallCompletedState>().Any(c => c.ToolCallId == toolCallId);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AChildsChat_IsPromptedAndQueued_InItsOwnSession()
    {
        string parent = "", child = "";
        await using var rig = await Rig.StartAsync(before: async r =>
        {
            parent = await r.NewPromptedAsync("claude", "Coordinate");
            child = await r.NewPromptedAsync("kimi", "Do the part");
            Adopt(r.Service, child, parent);
        });
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "the tree is one session");
        var childChat = AhpNames.ChatUri(child);
        await vscode.SubscribeAsync(childChat);

        // A prompt in the child's chat goes to the child's own session, not the root's.
        await Send(vscode, childChat, "t1", "Next step");
        await TurnEndedAsync(vscode, childChat, "t1");
        Assert.IsTrue(rig.Kimi.Prompts.Any(p => p.SessionId == child && p.Text == "Next step"), "the child's agent got it");
        Assert.IsFalse(rig.Claude.Prompts.Any(p => p.Text == "Next step"), "the root's agent did not");

        // A queued message waits for the child's turn and goes to its own session after it.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocks = 0;
        rig.Kimi.BeforePrompt = async sid =>
        {
            if (sid == child && Interlocked.Increment(ref blocks) == 1)
            {
                started.TrySetResult();
                await release.Task;
            }
        };
        await Send(vscode, childChat, "t2", "Plan the tree");
        await started.Task.WaitAsync(Wait);
        await vscode.Client.DispatchAsync(childChat, new StateAction(new ChatPendingMessageSetAction
        {
            Kind = PendingMessageKind.Queued, Id = "q1", Message = UserMessage("Plan the tests"),
        }), null, CancellationToken.None);
        await LinkHarness.Until(() => vscode.Actions(childChat).Any(a => a.Action.Value is ChatPendingMessageSetAction && a.Origin is not null), "queued");
        release.TrySetResult();
        await TurnEndedAsync(vscode, childChat, "t2");
        await TurnEndedAsync(vscode, childChat, "q1");
        Assert.IsTrue(rig.Kimi.Prompts.Any(p => p.SessionId == child && p.Text == "Plan the tree"));
        Assert.IsTrue(rig.Kimi.Prompts.Any(p => p.SessionId == child && p.Text == "Plan the tests"), "the queued message went to the child");
        Assert.IsFalse(rig.Claude.Prompts.Any(p => p.Text is "Plan the tree" or "Plan the tests"), "the root's agent got none of them");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ACancelInAChildsChat_ReachesItsOwnSession()
    {
        string parent = "", child = "";
        await using var rig = await Rig.StartAsync(before: async r =>
        {
            parent = await r.NewPromptedAsync("claude", "Coordinate");
            child = await r.NewPromptedAsync("kimi", "Do the part");
            Adopt(r.Service, child, parent);
        });
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "the tree is one session");
        var childChat = AhpNames.ChatUri(child);
        await vscode.SubscribeAsync(childChat);

        rig.Kimi.DuringPrompt = async (agent, sid) =>
        {
            await agent.Update(sid, new SessionUpdateAgentMessageChunk { Content = new TextContent { Text = "Working" }, MessageId = "m1" });
            await LinkHarness.Until(() => { lock (rig.Kimi.Adapter.Methods) return rig.Kimi.Adapter.Methods.Contains(AcpMethods.Agent.SessionCancel); }, "the cancel reached the child's agent");
        };
        await Send(vscode, childChat, "t1", "Long task");
        await LinkHarness.Until(() => vscode.Of<ChatResponsePartAction>(childChat).Length == 1, "the child's turn runs");
        await vscode.Client.DispatchAsync(childChat, new StateAction(new ChatTurnCancelledAction { TurnId = "t1", Duration = 1 }), null, CancellationToken.None);
        await TurnEndedAsync(vscode, childChat, "t1");
        Assert.IsNull(vscode.Actions(childChat).Single(a => a.Action.Value is ChatTurnCancelledAction).RejectionReason);
        await LinkHarness.Until(() => !rig.Face.Settling(child), "the cancelled child turn's end mark came");
        Assert.IsFalse(rig.Claude.Prompts.Any(p => p.Text == "Long task"));
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AChildOfAChild_KeepsItsDepth_AndItsCardIsInItsOwnParentsChat()
    {
        string parent = "", child = "", grand = "";
        await using var rig = await Rig.StartAsync(before: async r =>
        {
            parent = await r.NewPromptedAsync("claude", "Coordinate");
            child = await r.NewPromptedAsync("kimi", "Do the part");
            grand = await r.NewPromptedAsync("claude", "Plan the leaf");
            Adopt(r.Service, child, parent);
            Adopt(r.Service, grand, child);
        });
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "one root session at the top");
        var parentChat = AhpNames.ChatOf(AhpNames.SessionUri(parent));
        var childChat = AhpNames.ChatUri(child);
        var grandChat = AhpNames.ChatUri(grand);
        await vscode.SubscribeAsync(parentChat);
        await vscode.SubscribeAsync(childChat);
        await vscode.SubscribeAsync(grandChat);

        var item = (await vscode.ListAsync()).Items.Single();
        var childSummary = item.Chats!.Single(c => c.Resource == childChat);
        var grandSummary = item.Chats!.Single(c => c.Resource == grandChat);
        var childOrigin = (ChatOriginTool)childSummary.Origin!.Value!;
        var grandOrigin = (ChatOriginTool)grandSummary.Origin!.Value!;
        Assert.AreEqual(parentChat, childOrigin.Chat);
        Assert.AreEqual(AhpFace.ChildToolCallId(child), childOrigin.ToolCallId);
        Assert.AreEqual(childChat, grandOrigin.Chat, "the grandchild's parent is its own parent's chat");
        Assert.AreEqual(AhpFace.ChildToolCallId(grand), grandOrigin.ToolCallId);
        Assert.AreEqual(ChatInteractivity.Full, grandSummary.Interactivity);

        var parentState = (await vscode.SubscribeAsync(parentChat)).State.Chat!;
        Assert.IsTrue(HasCard(parentState, AhpFace.ChildToolCallId(child)));
        Assert.IsFalse(HasCard(parentState, AhpFace.ChildToolCallId(grand)), "the grandchild's card is not in the root's chat");
        var childState = (await vscode.SubscribeAsync(childChat)).State.Chat!;
        var grandCard = CardOf(childState, AhpFace.ChildToolCallId(grand));
        var leaf = (ToolResultSubagentContent)grandCard.Content!.Single().Value!;
        Assert.AreEqual(grandChat, leaf.Resource);
        Assert.AreEqual("Plan the leaf", leaf.Title);
        var grandChatState = (await vscode.SubscribeAsync(grandChat)).State.Chat!;
        Assert.AreEqual(ChatInteractivity.Full, grandChatState.Interactivity);

        // A prompt in the grandchild's chat goes to the grandchild's own session.
        await Send(vscode, grandChat, "t1", "Leaf task");
        await TurnEndedAsync(vscode, grandChat, "t1");
        Assert.IsTrue(rig.Claude.Prompts.Any(p => p.SessionId == grand && p.Text == "Leaf task"));
        Assert.IsFalse(rig.Claude.Prompts.Any(p => p.SessionId == parent && p.Text == "Leaf task"));
        Assert.IsFalse(rig.Kimi.Prompts.Any(p => p.Text == "Leaf task"));
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AChildSpawnedDuringAnOpenParentTurn_IsACardInThatTurn()
    {
        string parent = "";
        await using var rig = await Rig.StartAsync(before: async r => parent = await r.NewPromptedAsync("claude", "Coordinate"));
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "listed");
        var sessionUri = AhpNames.SessionUri(parent);
        var parentChat = AhpNames.ChatOf(sessionUri);
        await vscode.SubscribeAsync(sessionUri);
        await vscode.SubscribeAsync(parentChat);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.DuringPrompt = (_, _) => release.Task;

        await Send(vscode, parentChat, "t1", "Plan the tree");
        await LinkHarness.Until(() => rig.Claude.Prompts.Any(p => p.Text == "Plan the tree"), "the parent's turn runs");
        var child = await rig.NewPromptedAsync("kimi", "Do the part");
        Adopt(rig.Service, child, parent);
        var cardId = AhpFace.ChildToolCallId(child);
        await LinkHarness.Until(() => vscode.Of<ChatToolCallCompleteAction>(parentChat).Any(a => a.ToolCallId == cardId), "the card in the open turn");

        Assert.AreEqual("t1", vscode.Of<ChatToolCallCompleteAction>(parentChat).Single(a => a.ToolCallId == cardId).TurnId);
        Assert.AreEqual(0, vscode.Of<ChatTurnStartedAction>(parentChat).Count(t => t.TurnId.StartsWith("spawn-", StringComparison.Ordinal)),
            "no face-owned turn while the parent's turn is open");
        var state = (await vscode.SubscribeAsync(parentChat)).State.Chat!;
        Assert.AreEqual("t1", state.ActiveTurn!.Id);
        Assert.IsTrue(HasCard(state, cardId), "the card is in the active turn");
        release.TrySetResult();
        await TurnEndedAsync(vscode, parentChat, "t1");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AChildWithNoParentTurn_Live_IsOneCompletedFaceTurn_AndNoDuplicateOnRefresh()
    {
        string parent = "";
        await using var rig = await Rig.StartAsync(before: async r => parent = await r.NewPromptedAsync("claude", "Coordinate"));
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "listed");
        var parentChat = AhpNames.ChatOf(AhpNames.SessionUri(parent));
        await vscode.SubscribeAsync(parentChat);

        var child = await rig.NewPromptedAsync("kimi", "Do the part");
        Adopt(rig.Service, child, parent);
        var cardId = AhpFace.ChildToolCallId(child);
        await LinkHarness.Until(() => vscode.Of<ChatToolCallCompleteAction>(parentChat).Any(a => a.ToolCallId == cardId), "the card");
        var state = (await vscode.SubscribeAsync(parentChat)).State.Chat!;
        Assert.AreEqual(2, state.Turns.Count, "the old turn and one face-owned spawn turn");
        var spawn = state.Turns[1];
        Assert.AreEqual("", spawn.Message.Text);
        Assert.AreEqual(MessageKind.Agent, spawn.Message.Origin.Kind);
        Assert.AreEqual(TurnState.Complete, spawn.State);
        Assert.AreEqual(cardId, ((ToolCallCompletedState)((ToolCallResponsePart)spawn.ResponseParts.Single().Value!).ToolCall.Value!).ToolCallId);

        // A list refresh with a changed title does not card the child again.
        rig.Service.Store.Update(child, "kimi", r => { r.Title = "Renamed"; r.TitleSource = "spawn"; });
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Single().Chats!.Any(c => c.Title == "Renamed"), "the list refreshed");
        await Task.Delay(150);
        Assert.AreEqual(1, vscode.Actions(parentChat).Count(a => a.Action.Value is ChatToolCallCompleteAction c && c.ToolCallId == cardId), "one card");
        Assert.AreEqual(2, (await vscode.SubscribeAsync(parentChat)).State.Chat!.Turns.Count);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ChildrenInAReplay_AreOneCardTurn_InCreatedAtOrder()
    {
        string parent = "", first = "", second = "";
        await using var rig = await Rig.StartAsync(before: async r =>
        {
            parent = await r.NewPromptedAsync("claude", "Coordinate");
            first = await r.NewPromptedAsync("kimi", "First task");
            second = await r.NewPromptedAsync("kimi", "Second task");
            Adopt(r.Service, first, parent, new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero));
            Adopt(r.Service, second, parent, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        });
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "one root");
        var item = (await vscode.ListAsync()).Items.Single();
        Assert.AreEqual(AhpNames.Time(rig.Service.Store.Get(parent)!.CreatedAt), item.CreatedAt, "the conductor's createdAt is the summary's");

        var parentChat = AhpNames.ChatOf(AhpNames.SessionUri(parent));
        var state = (await vscode.SubscribeAsync(parentChat)).State.Chat!;
        Assert.AreEqual(2, state.Turns.Count, "the journal's turn and one card turn for both children");
        var cardTurn = state.Turns[1];
        Assert.AreEqual("", cardTurn.Message.Text);
        Assert.AreEqual(MessageKind.Agent, cardTurn.Message.Origin.Kind);
        Assert.AreEqual(TurnState.Complete, cardTurn.State);
        Assert.AreEqual(2, cardTurn.ResponseParts.Count);
        var cards = cardTurn.ResponseParts.Select(p => (ToolCallCompletedState)((ToolCallResponsePart)p.Value!).ToolCall.Value!).ToList();
        Assert.AreEqual(AhpFace.ChildToolCallId(second), cards[0].ToolCallId, "the earlier createdAt comes first");
        Assert.AreEqual(AhpFace.ChildToolCallId(first), cards[1].ToolCallId);
        Assert.AreEqual("Second task", ((ToolResultSubagentContent)cards[0].Content!.Single().Value!).Title);
        Assert.AreEqual("First task", ((ToolResultSubagentContent)cards[1].Content!.Single().Value!).Title);
        foreach (var child in new[] { first, second })
        {
            var origin = (ChatOriginTool)item.Chats!.Single(c => c.Resource == AhpNames.ChatUri(child)).Origin!.Value!;
            Assert.AreEqual(parentChat, origin.Chat);
            Assert.AreEqual(AhpFace.ChildToolCallId(child), origin.ToolCallId);
        }

        // A later list refresh does not add the cards again.
        rig.Service.Store.Update(first, "kimi", r => { r.Title = "Renamed"; r.TitleSource = "spawn"; });
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Single().Chats!.Any(c => c.Title == "Renamed"), "refreshed");
        var again = (await vscode.SubscribeAsync(parentChat)).State.Chat!;
        Assert.AreEqual(2, again.Turns.Count);
        Assert.AreEqual(2, again.Turns[1].ResponseParts.Count);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AnApprovalInAChildsChat_IsShownAndAnsweredThere()
    {
        string parent = "", child = "";
        await using var rig = await Rig.StartAsync(before: async r =>
        {
            parent = await r.NewPromptedAsync("claude", "Coordinate");
            child = await r.NewPromptedAsync("kimi", "Do the part");
            Adopt(r.Service, child, parent);
        });
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "listed");
        var sessionUri = AhpNames.SessionUri(parent);
        var childChat = AhpNames.ChatUri(child);
        await vscode.SubscribeAsync(sessionUri);
        await vscode.SubscribeAsync(childChat);

        var outcome = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Kimi.DuringPrompt = async (agent, sid) =>
        {
            await agent.Update(sid, new ToolCall { ToolCallId = "w1", Title = "Write notes.md", Kind = ToolKind.Edit, Status = AcpToolCallStatus.Pending });
            outcome.TrySetResult(await agent.Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, AcpJson.ToNode(new RequestPermissionRequest
            {
                SessionId = sid, ToolCall = new ToolCallUpdate { ToolCallId = "w1", Title = "Write notes.md" },
                Options = [new PermissionOption { OptionId = "yes", Name = "Allow", Kind = PermissionOptionKind.AllowOnce }],
            })!));
            await agent.Update(sid, new SessionUpdateToolCallUpdate { ToolCallId = "w1", Status = AcpToolCallStatus.Completed });
        };
        await Send(vscode, childChat, "t1", "Next step");
        await LinkHarness.Until(() => vscode.Of<SessionInputNeededSetAction>(sessionUri).Length == 1, "the approval is in the session's inputNeeded");
        var needed = (SessionToolConfirmationRequest)vscode.Of<SessionInputNeededSetAction>(sessionUri)[0].Request.Value!;
        Assert.AreEqual(childChat, needed.Chat);
        Assert.AreEqual("t1", needed.TurnId);
        var pending = (ToolCallPendingConfirmationState)needed.ToolCall.Value!;
        Assert.AreEqual("w1", pending.ToolCallId);

        await vscode.Client.DispatchAsync(childChat, new StateAction(new ChatToolCallConfirmedAction
        {
            TurnId = "t1", ToolCallId = "w1", Approved = true, Confirmed = ToolCallConfirmationReason.UserAction,
        }), null, CancellationToken.None);
        var answer = await outcome.Task.WaitAsync(Wait);
        Assert.AreEqual("yes", (string?)answer?["outcome"]?["optionId"]);
        await LinkHarness.Until(() => vscode.Of<SessionInputNeededRemovedAction>(sessionUri).Length == 1, "the answered approval left inputNeeded");
        await TurnEndedAsync(vscode, childChat, "t1");
        Assert.IsFalse(rig.Claude.Prompts.Any(p => p.Text == "Next step"));
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task ADisposedParent_LeavesItsChildARootSession_AndAnArchivedOneKeepsTheEdge()
    {
        string parent = "", child = "";
        await using var rig = await Rig.StartAsync(before: async r =>
        {
            parent = await r.NewPromptedAsync("kimi", "Coordinate");
            child = await r.NewPromptedAsync("claude", "Do the part");
            Adopt(r.Service, child, parent);
        });
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "one root");

        rig.Service.Store.Update(parent, "kimi", r => r.Archived = true);
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Single().Status.HasFlag(SessionStatus.IsArchived), "the parent archived");
        var archived = (await vscode.ListAsync()).Items.Single().Chats!.Single(c => c.Resource == AhpNames.ChatUri(child));
        Assert.AreEqual("tool", ((ChatOriginTool)archived.Origin!.Value!).Kind, "an archived parent keeps the child's edge");
        rig.Service.Store.Update(parent, "kimi", r => r.Archived = false);
        await LinkHarness.Until(() => !vscode.ListAsync().Result.Items.Single().Status.HasFlag(SessionStatus.IsArchived), "unarchived");

        await vscode.Client.RequestAsync<DisposeSessionParams, ListSessionsResult>("disposeSession",
            new DisposeSessionParams { Channel = AhpNames.SessionUri(parent) }, CancellationToken.None).WaitAsync(Wait);
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Any(i => i.Resource == AhpNames.SessionUri(child)), "the child is a root session of its own");
        var promoted = (await vscode.ListAsync()).Items.Single(i => i.Resource == AhpNames.SessionUri(child));
        var own = promoted.Chats!.Single();
        Assert.AreEqual(AhpNames.ChatUri(child), own.Resource);
        Assert.AreEqual("user", ((ChatOriginUser)own.Origin!.Value!).Kind);
        Assert.IsFalse((await vscode.ListAsync()).Items.Any(i => i.Resource == AhpNames.SessionUri(parent)));
    }
}
