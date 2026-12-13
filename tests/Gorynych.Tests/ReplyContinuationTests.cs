using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class ReplyContinuationTests
{
    [TestMethod]
    public void SameStoreChecksWaitAtCommitButRetriedReceiptSurvivesEviction()
    {
        var store = new MailboxStore(Path.Combine(TestDirs.New(), "mailbox.json"), capacity: 3, waitCapacity: 1);
        store.Accept("owner", "parent", "child", "work", delegation: true);
        store.Accept("wait", "child", "peer", "question", expectReply: true);
        var gen = (string)store.FindAssignment("owner", "child")!["generation"]!;
        var target = store.ContinuationWait("wait", "child")!; target["kind"] = "reply_wait";
        target.Remove("state"); target.Remove("requestDelivery"); target.Remove("replyDelivery");
        store.CancelReplyWait("wait", "child"); store.MarkStarted("wait", "peer"); store.MarkDelivered("wait", "peer");
        store.Accept("replacement", "child", "peer", "new question", expectReply: true);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.UpdateContinuation("owner", "child", gen, 1, "old", "register", target));
        Assert.AreEqual(1L, (long)store.FindAssignment("owner", "child")!["revision"]!);
        var next = store.ContinuationWait("replacement", "child")!; next["kind"] = "reply_wait";
        next.Remove("state"); next.Remove("requestDelivery"); next.Remove("replyDelivery");
        store.UpdateContinuation("owner", "child", gen, 1, "registered", "register", next);
        store.CancelReplyWait("replacement", "child"); store.MarkStarted("replacement", "peer"); store.MarkDelivered("replacement", "peer");
        store.Accept("third", "child", "peer", "third", expectReply: true);
        Assert.AreEqual(2L, (long)store.UpdateContinuation("owner", "child", gen, 1, "registered", "register", next)["revision"]!);
        store.TransitionAssignment("owner", "parent", 2, "cancel", "cancelled", "stop", generation: gen);
        Assert.ThrowsExactly<InvalidOperationException>(() => store.UpdateContinuation("owner", "child", gen, 3, "late", "register", next));
        Assert.IsNull(store.FindAssignment("owner", "child")!["continuation"]);
    }

    [TestMethod]
    [DataRow("spawn")]
    [DataRow("delegation")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task TargetEvictionAndOwnerCancellationBetweenLookupAndCommit(string ownerSource)
    {
        var dir = TestDirs.New(); var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "continuation-race",
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [agent.Adapter]);
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> New() => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = dir, Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "kimi" } })).SessionId;
        var parent = await New(); var child = await New(); var grandchild = await New();
        service.Store.Update(child, "kimi", r => r.ParentSessionId = parent, durable: true);
        service.ReplyMailbox.AssignmentCapacityForTests = ownerSource == "spawn" ? 1 : 2;
        if (ownerSource == "spawn") service.Store.CommitSpawnAssignment(child, "owner");
        else service.ReplyMailbox.Accept("owner", parent, child, "work", delegation: true);
        service.ReplyMailbox.Accept("target", child, grandchild, "target", delegation: true);
        var owner = ownerSource == "spawn" ? service.Store.FindSpawnAssignment("owner", child)! : service.ReplyMailbox.FindAssignment("owner", child)!;
        var generation = (string)owner["generation"]!; var targetGeneration = (string)service.ReplyMailbox.FindAssignment("target", child)!["generation"]!;
        JsonObject Request(string targetId, string targetGen, string op) => new() { ["source"] = ownerSource, ["assignmentId"] = "owner", ["generation"] = generation,
            ["expectedRevision"] = 1, ["operationId"] = op, ["action"] = "register", ["targetSource"] = "delegation", ["targetAssignmentId"] = targetId,
            ["targetGeneration"] = targetGen, ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = agent.Tokens[child] } };
        service.ContinuationAfterLookupForTests = () =>
        {
            service.ContinuationAfterLookupForTests = null;
            service.ReplyMailbox.TransitionAssignment("target", child, 1, "target-cancel", "cancelled", "done", generation: targetGeneration);
            service.ReplyMailbox.Accept("replacement", child, grandchild, "replacement", delegation: true);
        };
        var task = client.Rpc.SendRequestAsync(GorynychProtocol.MethodUpdateContinuation, Request("target", targetGeneration, "race"));
        if (ownerSource == "delegation") await Assert.ThrowsExactlyAsync<JsonRpcException>(() => task.WaitAsync(TimeSpan.FromSeconds(10)));
        else
        {
            var result = await task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual("unavailable", (string?)result!["continuation"]!["state"]);
            // Withdraw so the next operation can race cancellation of the owner.
            await client.Rpc.SendRequestAsync(GorynychProtocol.MethodUpdateContinuation, new JsonObject { ["source"] = ownerSource,
                ["assignmentId"] = "owner", ["generation"] = generation, ["expectedRevision"] = 2, ["operationId"] = "withdraw",
                ["action"] = "withdraw", ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = agent.Tokens[child] } }).WaitAsync(TimeSpan.FromSeconds(10));
        }
        var replacementGeneration = (string)service.ReplyMailbox.FindAssignment("replacement", child)!["generation"]!;
        var ownerRevision = ownerSource == "spawn" ? 3L : 1L;
        service.ContinuationAfterLookupForTests = () =>
        {
            service.ContinuationAfterLookupForTests = null;
            if (ownerSource == "spawn") service.Store.TransitionSpawnAssignment(child, "owner", parent, ownerRevision, "cancel-owner", "cancelled", "done", generation: generation);
            else service.ReplyMailbox.TransitionAssignment("owner", parent, ownerRevision, "cancel-owner", "cancelled", "done", generation: generation);
        };
        var next = Request("replacement", replacementGeneration, "after-cancel"); next["expectedRevision"] = ownerRevision;
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => client.Rpc.SendRequestAsync(GorynychProtocol.MethodUpdateContinuation, next).WaitAsync(TimeSpan.FromSeconds(10)));
        var final = ownerSource == "spawn" ? service.Store.FindSpawnAssignment("owner", child)! : service.ReplyMailbox.FindAssignment("owner", child)!;
        Assert.AreEqual("cancelled", (string?)final["status"]); Assert.IsNull(final["continuation"]);
        Assert.AreEqual("open", (string?)service.ReplyMailbox.FindAssignment("replacement", child)!["status"]);
    }

    [TestMethod]
    [DataRow("spawn")]
    [DataRow("delegation")]
    [Timeout(60000, CooperativeCancellation = true)]
    public async Task ChildFinishesBetweenLookupAndRegistration(string ownerSource)
    {
        var dir = TestDirs.New(); var agent = new LifecycleAgent("kimi", canDelete: true);
        await using var service = new Conductor(new ConductorOptions { DataDirectory = dir, ServiceId = "continuation-completion-race",
            PeerServerCommand = ["svc.exe", "peers", "--pipe", "p"] }, [agent.Adapter]);
        await using var client = await TestClient.ConnectAsync(service);
        async Task<string> New() => (await client.Rpc.RequestAsync<NewSessionRequest, NewSessionResponse>(AcpMethods.Agent.SessionNew,
            new NewSessionRequest { Cwd = dir, Meta = new JsonObject { [GorynychProtocol.MetaAgent] = "kimi" } })).SessionId;
        var parent = await New(); var child = await New(); var grandchild = await New();
        service.Store.Update(child, "kimi", r => r.ParentSessionId = parent, durable: true);
        if (ownerSource == "spawn") service.Store.CommitSpawnAssignment(child, "owner");
        else service.ReplyMailbox.Accept("owner", parent, child, "work", delegation: true);
        service.ReplyMailbox.Accept("target", child, grandchild, "target", delegation: true);
        var owner = ownerSource == "spawn" ? service.Store.FindSpawnAssignment("owner", child)! : service.ReplyMailbox.FindAssignment("owner", child)!;
        var targetGeneration = (string)service.ReplyMailbox.FindAssignment("target", child)!["generation"]!;
        service.ContinuationAfterLookupForTests = () =>
        {
            service.ContinuationAfterLookupForTests = null;
            service.ReplyMailbox.TransitionAssignment("target", grandchild, 1, "complete", "completed", "done", generation: targetGeneration);
        };
        var result = await client.Rpc.SendRequestAsync(GorynychProtocol.MethodUpdateContinuation, new JsonObject { ["source"] = ownerSource,
            ["assignmentId"] = "owner", ["generation"] = (string)owner["generation"]!, ["expectedRevision"] = 1,
            ["operationId"] = "register", ["action"] = "register", ["targetSource"] = "delegation", ["targetAssignmentId"] = "target",
            ["targetGeneration"] = targetGeneration, ["_meta"] = new JsonObject { [GorynychProtocol.MetaPeerToken] = agent.Tokens[child] } }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual("ready", (string?)result!["continuation"]!["state"]);
        Assert.AreEqual("completed", (string?)result["continuation"]!["reason"]);
        Assert.AreEqual("open", (string?)result["status"]);
    }


}
