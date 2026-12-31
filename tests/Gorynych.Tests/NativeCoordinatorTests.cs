using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed partial class NativeCoordinatorTests
{
    const string Codex = "codex-acp", Claude = "claude-acp", A = "root-a", B = "root-b";
    readonly string directory = TestDirs.New();
    readonly string a = TestDirs.New(), b = TestDirs.New();
    readonly ConcurrentQueue<NativePeerInput> writes = new();
    NativeCoordinatorOptions Options => new(Environment.ProcessPath!, directory);

    static JsonObject State(string activity = "idle", int? count = 0, bool cancel = false) => new()
    {
        ["sessionUpdate"] = "state_update", ["state"] = activity,
        ["background"] = count is null ? null : count == 0 ? new JsonArray() : new JsonArray("tool"),
        ["stopReason"] = cancel ? "cancelled" : null,
    };
    static JsonObject User(string id, string? text, bool chunk = false)
    {
        JsonNode? part = text is null ? null : new JsonObject { ["type"] = "text", ["text"] = text };
        return new JsonObject
        {
            ["sessionUpdate"] = chunk ? "user_message_chunk" : "user_message", ["messageId"] = id,
            ["content"] = chunk ? part : part is null ? new JsonArray() : new JsonArray(part),
        };
    }

    static string Id() => Guid.NewGuid().ToString("N");
    static JsonObject Args(INativePeerOpening sender, string? delivery = null, string? link = null,
        string? id = null, string target = B, string body = "the same message")
    {
        var query = new JsonObject
        {
            [link is null ? "sessionId" : "messageId"] = link ?? target, ["text"] = body,
            ["_meta"] = new JsonObject
            {
                [GorynychProtocol.MetaPeerToken] = sender.Server.Args[4],
                [GorynychProtocol.MetaMessageRequestId] = id ?? Id(),
            },
        };
        if (delivery is not null) query["delivery"] = delivery;
        return query;
    }

    static async Task<JsonObject> Send(NativeCoordinator c, JsonObject request) =>
        (await c.RequestAsync(request.ContainsKey("messageId") ? GorynychProtocol.MethodReplyMessage
            : GorynychProtocol.MethodSendMessage, request, default))!.AsObject();

    static async Task<JsonObject> List(NativeCoordinator c, INativePeerOpening caller, string? query = null,
        bool archived = false, string? cursor = null) =>
        (await c.RequestAsync(GorynychProtocol.MethodPeers, new JsonObject
        {
            ["token"] = caller.Server.Args[4], ["paged"] = true, ["query"] = query,
            ["includeArchived"] = archived, ["cursor"] = cursor,
        }, default))!.AsObject();

    INativePeerOpening Open(NativeCoordinator c, bool second = false, NativePeerSubmit? send = null,
        bool create = false, string? root = null, string? workspace = null, bool idle = true)
    {
        root ??= second ? B : A;
        var o = c.Offer(second ? Claude : Codex, create ? null : root)!;
        Assert.IsNotNull(o);
        if (idle) o.Observe(State(), replay: false);
        Assert.IsTrue(o.Publish(root, workspace ?? (second ? b : a), "My " + root, supportsSteer: true, send ?? ((input, _) =>
        {
            if (!input.TryCommit()) return Task.FromResult<string?>(null);
            writes.Enqueue(input);
            var id = Id();
            o.Observe(User(id, input.Text), false);
            o.Observe(State("running"), false);
            return Task.FromResult<string?>(id);
        })));
        return o;
    }

    static async Task Until(Func<bool> done)
    {
        var time = Stopwatch.StartNew();
        while (!done())
        {
            if (time.Elapsed > TimeSpan.FromSeconds(15)) Assert.Fail("Timed out waiting for the native peer state.");
            await Task.Delay(10);
        }
    }

    static Task Settled(NativeCoordinator c) =>
        Until(() => c.Status() is { Pending: 0, InFlight: 0, Uncertain: 0 });

    [TestMethod]
    public async Task GrantsRequireAnExactSuccessfulOpeningAndAreRevokedPerRoot()
    {
        var selected = new List<NativePeerAddress> { new(Codex, A), new(Claude, B) };
        await using var c = NativeCoordinator.Start(Options with { Allowed = selected });
        selected.Clear();
        Assert.Throws<IOException>(() => NativeCoordinator.Start(Options));
        Assert.IsNull(c.Offer("other", A));
        Assert.IsNull(c.Offer(Codex, null));
        Assert.IsNull(c.Offer(Claude, A));
        Assert.IsNull(c.Offer(Codex, "child"));
        using var first = Open(c);
        using var failed = c.Offer(Claude, B)!;
        Assert.IsFalse(failed.Publish("different", b, null, supportsSteer: true, (_, _) => throw new AssertFailedException()));
        Assert.IsFalse(failed.Publish(B, b, null, supportsSteer: true, (_, _) => throw new AssertFailedException()));
        using var offer = c.Offer(Claude, B)!;
        Assert.AreEqual(0, (await List(c, first))["sessions"]!.AsArray().Count);
        await Assert.ThrowsAsync<JsonRpcException>(() => List(c, offer));
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(first)));
        using var second = Open(c, true);
        Assert.IsFalse(offer.Publish(B, b, null, supportsSteer: true, (_, _) => throw new AssertFailedException()));
        Assert.AreEqual(B, (string?)(await List(c, first))["sessions"]![0]!["session_id"]);
        second.Dispose();
        Assert.AreEqual(1, c.Status().Openings);
        using var replacement = Open(c, true);
        Assert.AreNotEqual(second.Server.Args[4], replacement.Server.Args[4]);
        await Assert.ThrowsAsync<JsonRpcException>(() => List(c, second));
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(second, target: A)));
        Assert.IsEmpty(writes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InterleavedTurnsQueueThenSteerAndReplyToMailboxIdentity(bool afterPermission)
    {
        await using var c = NativeCoordinator.Start(Options);
        using var first = Open(c, create: true);
        using var second = Open(c, second: true);
        first.Observe(User("question", "coordinate"), false);
        first.Observe(State("running"), false);
        var req = Args(first, "queue");
        var receipt = await Send(c, req);
        await Settled(c);
        Assert.AreEqual(1, writes.Count);
        Assert.IsFalse(writes.First().Steer);
        Assert.AreEqual(new NativePeerAddress(Codex, A), writes.First().Sender);
        string letter = (string)receipt["messageId"]!;
        StringAssert.Contains(writes.First().Text, "message_id " + letter);
        StringAssert.Contains(writes.First().Text, "from session_id " + A);
        Assert.AreEqual(letter, (string?)(await Send(c, req))["messageId"]);
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(first, id: letter, body: "conflict")));
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(first, link: letter)));
        if (afterPermission)
        {
            first.Observe(State("requires_action"), false);
            first.Observe(State("running"), false);
        }
        var answer = await Send(c, Args(second, link: letter));
        await Settled(c);
        Assert.AreEqual("steer", (string?)answer["delivery"]);
        Assert.AreEqual(2, writes.Count);
        Assert.IsTrue(writes.Last().Steer);
        StringAssert.Contains(writes.Last().Text, "reply_to " + letter);
        await Send(c, Args(second, "queue", target: A));
        Assert.AreEqual(1, c.Status().Pending);
        await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(second, "steer", target: A)));
        first.Observe(State(), false);
        await Settled(c);
        Assert.AreEqual(3, writes.Count);
        Assert.IsFalse(writes.Last().Steer);
    }

    [TestMethod]
    public async Task FiltersPagedDirectoryAndRefusesAmbiguousRawIds()
    {
        var overlay = new NativeArchiveOverlay(Path.Combine(directory, "overlay"));
        await using var c = NativeCoordinator.Start(Options, overlay);
        using var first = Open(c);
        using var second = Open(c, true);
        overlay.SetArchived(Claude, B, true);
        using (var collision = Open(c, root: B))
        {
            Assert.AreEqual(0, (await List(c, first, archived: true))["sessions"]!.AsArray().Count);
            await Assert.ThrowsAsync<JsonRpcException>(() => Send(c, Args(first)));
        }
        var hidden = await List(c, first);
        Assert.AreEqual(1, (int)hidden["hiddenArchived"]!);
        Assert.AreEqual(0, hidden["sessions"]!.AsArray().Count);
        Assert.IsTrue((bool)(await List(c, first, "My root-B", archived: true))["sessions"]![0]!["archived"]!);
        for (int i = 0; i < 35; i++) Open(c, root: "more-" + i);
        var initial = await List(c, first, "more");
        Assert.AreEqual(30, initial["sessions"]!.AsArray().Count);
        var cursor = (string)initial["nextCursor"]!;
        var last = await List(c, first, "more", cursor: cursor);
        Assert.AreEqual(5, last["sessions"]!.AsArray().Count);
        Assert.IsNull(last["nextCursor"]);
        await Assert.ThrowsAsync<JsonRpcException>(() => List(c, first, "missing", cursor: cursor));
        Assert.IsEmpty(writes);
    }
}
