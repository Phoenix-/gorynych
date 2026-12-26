using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Storage only. Model what survived at the adapter, never infer an RPC outcome
    // from history. A lost response can leave the same evidence as a delivered one.
    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, true)]
    [DataRow(true, false)]
    public async Task ColdNativeReplayNeedsNoServiceAliasForAdapterOwnedInputs(bool secondInserted, bool proven)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        var dir = TestDirs.New();
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = dir, ServiceId = "adapter-owned", AcpV2 = true,
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var opened = await client.Rpc.SendRequestAsync("session/new", new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var id = (string)opened!["sessionId"]!;
        var scope = new NativeScope(agent.Name, id);
        var path = Path.Combine(dir, "capture.db");
        var stream = new NativeIngress(32, 32768);
        stream.Created(id, stream.BeforeNew());
        void Input(string key) => stream.Append(new(id, null, new()
        {
            ["sessionUpdate"] = "user_message_chunk", ["messageId"] = key,
            ["content"] = new JsonObject { ["type"] = "text", ["text"] = "same" }
        }));
        void Idle() => stream.Append(new(id, null, new()
        {
            ["sessionUpdate"] = "state_update", ["state"] = "idle", ["background"] = new JsonArray()
        }));
        Input("adapter-first");
        Idle();
        var cut = stream.Capture(id);
        Assert.IsNotNull(cut);
        if (proven) cut = cut with { Proof = NativeRangeProof.Create(NativeRangeProof.Base, cut.End, cut.Rows) };
        var store = new SqliteNativeIngressStore(path);
        var route = new NativeRouteChange(scope, null, cut.End.Connection);
        Assert.AreEqual(NativeCommitResult.Committed, store.ChangeRoute(route));
        Assert.AreEqual(NativeCommitResult.Committed, store.InstallBase(scope, route.Token, null, cut, "host"));

        // An identical request cancelled before dispatch adds nothing. If the
        // adapter inserted it, only its own event carries the second identity.
        if (secondInserted) Input("adapter-second");
        Idle();
        var delta = stream.Read(id, cut.End);
        if (proven) delta = delta with { Proof = NativeRangeProof.Create(cut.End.Position, delta.Next, delta.Updates) };
        Assert.AreEqual(NativeCommitResult.Committed,
            store.Bind(scope, route.Token).TryCommit(scope, cut.End, delta, "host"));

        var cold = new SqliteNativeIngressStore(path);
        var view = cold.ReadVerifiedView(scope, route.Token);
        if (!proven)
        {
            Assert.AreEqual(delta.Next, cold.ReadCheckpoint(scope));
            Assert.IsNull(view);
            return;
        }
        Assert.IsNotNull(view);
        Assert.AreEqual(delta.Next, view.Checkpoint);
        Assert.IsNull(view.Inputs);
        var feed = service.Feed(id);
        var target = feed.Clients().Single();
        var position = feed.Journal.LastPosition;
        var timing = new SessionOpenTiming(new JsonRpcRequest(JsonValue.Create(0)!, "session/resume", null), true, null);
        // Current live admission requires separate input evidence. Never
        // substitute the unbound diagnostic reader for that guard in production.
        Assert.IsFalse(await feed.TryReplayNativeAsync(target, scope, cold, _ => delta.Next, null, timing, ct, route.Token));
        Assert.IsTrue(await feed.TryReplayNativeAsync(target, scope, cold, _ => delta.Next, null, timing, ct));
        await LinkHarness.Until(() => client.Rows.Any(r => (string?)r["sessionUpdate"] == "replay_complete"),
            "native input replay").WaitAsync(ct);
        var inputs = client.Rows.Where(r => (string?)r["sessionUpdate"] is "user_message" or "user_message_chunk").ToArray();
        string[] expected = secondInserted ? ["adapter-first", "adapter-second"] : ["adapter-first"];
        foreach (var kind in new[] { "user_message", "user_message_chunk" })
            CollectionAssert.AreEqual(expected, inputs.Where(r => (string?)r["sessionUpdate"] == kind)
                .Select(r => (string)r["messageId"]!).ToArray());
        Assert.AreEqual(position, feed.Journal.LastPosition);
        Assert.IsEmpty(agent.Prompts);
    }
}
