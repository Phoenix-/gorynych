using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Service.Ahp;
using Microsoft.AgentHostProtocol;

namespace Gorynych.Tests;

/// <summary>Step 3 of the face: one approval for both faces (docs/ahp-face.md, "Step 3").</summary>
public sealed partial class AhpFaceTests
{
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AnApproval_IsInZedAndInVsCode_TheFirstAnswerSettlesIt_AndTheOtherSideLetsItGo(bool zedFirst)
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.NewPromptedAsync("claude", "Port the parser");
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "listed");
        var sessionUri = AhpNames.SessionUri(id);
        var chatUri = AhpNames.ChatUri(id);
        await vscode.SubscribeAsync(sessionUri);
        await vscode.SubscribeAsync(chatUri); // the face has the session open: it takes the session's requests too
        var zedDecision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Zed.Approve = _ => zedDecision.Task;
        var outcome = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.DuringPrompt = async (agent, sid) => outcome.TrySetResult(await agent.Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission,
            AcpJson.ToNode(new RequestPermissionRequest
            {
                SessionId = sid, ToolCall = new ToolCallUpdate { ToolCallId = "w1", Title = "Write notes.md" },
                Options =
                [
                    new PermissionOption { OptionId = "yes", Name = "Allow", Kind = PermissionOptionKind.AllowOnce },
                    new PermissionOption { OptionId = "no", Name = "Reject", Kind = PermissionOptionKind.RejectOnce },
                ],
            })));

        var prompting = rig.PromptAsync(id, "Write the notes");
        await LinkHarness.Until(() => vscode.Of<SessionInputNeededSetAction>(sessionUri).Length == 1, "VS Code has it");
        await LinkHarness.Until(() => { lock (rig.Zed.Approvals) return rig.Zed.Approvals.Count == 1; }, "and Zed");
        var turn = ((SessionToolConfirmationRequest)vscode.Of<SessionInputNeededSetAction>(sessionUri)[0].Request.Value!).TurnId;

        if (zedFirst)
        {
            zedDecision.SetResult(new SelectedPermissionOutcome { OptionId = "no" });
            Assert.AreEqual("no", (string?)(await outcome.Task.WaitAsync(Wait))?["outcome"]?["optionId"], "Zed's answer");
            await LinkHarness.Until(() => vscode.Of<SessionInputNeededRemovedAction>(sessionUri).Length == 1, "VS Code's card goes");
            await LinkHarness.Until(() => vscode.Of<ChatToolCallReadyAction>(chatUri).Any(r => r.ToolCallId == "w1" && r.Confirmed == ToolCallConfirmationReason.NotNeeded)
                || vscode.Of<ChatTurnCompleteAction>(chatUri).Length > 0, "its tool call waits no more");
        }
        else
        {
            await vscode.Client.DispatchAsync(chatUri, new StateAction(new ChatToolCallConfirmedAction
            {
                TurnId = turn, ToolCallId = "w1", Approved = true, Confirmed = ToolCallConfirmationReason.UserAction,
            }), null, CancellationToken.None);
            Assert.AreEqual("yes", (string?)(await outcome.Task.WaitAsync(Wait))?["outcome"]?["optionId"], "VS Code's answer");
            await LinkHarness.Until(() => rig.Zed.Withdrawn == 1, "Zed's card goes ($/cancel_request)");
            zedDecision.SetResult(new SelectedPermissionOutcome { OptionId = "no" }); // too late: nothing changes
        }
        await prompting;
    }

    /// <summary>
    /// An approval that comes while the face still holds the turn's user message for the rest of its chunks belongs to
    /// that turn: answered from VS Code, it reaches the agent.
    /// </summary>
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AnApprovalThatComesWhileTheUsersMessageIsHeld_IsInItsTurn_AndAnswered()
    {
        await using var rig = await Rig.StartAsync(new AhpFaceOptions { HoldFor = TimeSpan.FromSeconds(3) });
        var id = await rig.NewPromptedAsync("claude", "Port the parser");
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "listed");
        var sessionUri = AhpNames.SessionUri(id);
        var chatUri = AhpNames.ChatUri(id);
        await vscode.SubscribeAsync(sessionUri);
        await vscode.SubscribeAsync(chatUri);
        rig.Zed.Approve = _ => new TaskCompletionSource<RequestPermissionOutcome>().Task; // Zed's person looks away
        var outcome = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.DuringPrompt = async (agent, sid) => outcome.TrySetResult(await agent.Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission,
            AcpJson.ToNode(new RequestPermissionRequest
            {
                SessionId = sid, ToolCall = new ToolCallUpdate { ToolCallId = "w1", Title = "Write notes.md" },
                Options = [new PermissionOption { OptionId = "yes", Name = "Allow", Kind = PermissionOptionKind.AllowOnce }],
            })));

        var prompting = rig.PromptAsync(id, "Write the notes");
        await LinkHarness.Until(() => vscode.Of<SessionInputNeededSetAction>(sessionUri).Length == 1, "VS Code has it");
        var turn = ((SessionToolConfirmationRequest)vscode.Of<SessionInputNeededSetAction>(sessionUri)[0].Request.Value!).TurnId;
        Assert.AreEqual("zed-2", turn, "the turn of Zed's prompt, not one of the agent's own");
        await vscode.Client.DispatchAsync(chatUri, new StateAction(new ChatToolCallConfirmedAction
        {
            TurnId = turn, ToolCallId = "w1", Approved = true, Confirmed = ToolCallConfirmationReason.UserAction,
        }), null, CancellationToken.None);
        Assert.AreEqual("yes", (string?)(await outcome.Task.WaitAsync(Wait))?["outcome"]?["optionId"]);
        await prompting;
    }

    /// <summary>An approval the face cannot show (its tool call finished already) is no answer: Zed's person answers it.</summary>
    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task AnApprovalTheFaceCannotShow_IsLeftToZed_NotCancelled()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.NewPromptedAsync("claude", "Port the parser");
        await using var vscode = await rig.ConnectAsync();
        await LinkHarness.Until(() => vscode.ListAsync().Result.Items.Count == 1, "listed");
        var sessionUri = AhpNames.SessionUri(id);
        await vscode.SubscribeAsync(sessionUri);
        await vscode.SubscribeAsync(AhpNames.ChatUri(id));
        var zedDecision = new TaskCompletionSource<RequestPermissionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Zed.Approve = _ => zedDecision.Task;
        var outcome = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Claude.DuringPrompt = async (agent, sid) =>
        {
            await agent.Update(sid, new ToolCall { ToolCallId = "w1", Title = "Write notes.md", Kind = ToolKind.Edit, Status = Gorynych.Acp.ToolCallStatus.Pending });
            await agent.Update(sid, new SessionUpdateToolCallUpdate { ToolCallId = "w1", Status = Gorynych.Acp.ToolCallStatus.Completed });
            outcome.TrySetResult(await agent.Rpc.SendRequestAsync(AcpMethods.Client.SessionRequestPermission, AcpJson.ToNode(new RequestPermissionRequest
            {
                SessionId = sid, ToolCall = new ToolCallUpdate { ToolCallId = "w1", Title = "Write notes.md" },
                Options = [new PermissionOption { OptionId = "yes", Name = "Allow", Kind = PermissionOptionKind.AllowOnce }],
            })));
        };

        var prompting = rig.PromptAsync(id, "Write the notes");
        await LinkHarness.Until(() => { lock (rig.Zed.Approvals) return rig.Zed.Approvals.Count == 1; }, "Zed has it");
        await Task.Delay(300);
        Assert.IsFalse(outcome.Task.IsCompleted, "the face's refusal is no answer");
        Assert.AreEqual(0, vscode.Of<SessionInputNeededSetAction>(sessionUri).Length, "nothing shown in VS Code");
        zedDecision.SetResult(new SelectedPermissionOutcome { OptionId = "yes" });
        Assert.AreEqual("yes", (string?)(await outcome.Task.WaitAsync(Wait))?["outcome"]?["optionId"], "Zed's person answers it");
        await prompting;
    }
}
