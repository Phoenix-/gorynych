using System.Text.Json.Nodes;
using Gorynych.Service;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(true, "missing", false)]
    [DataRow(true, "text", false)]
    [DataRow(true, "false", false)]
    [DataRow(false, "true", false)]
    [DataRow(true, "true", true)]
    public async Task NativeStreamingLivePacingRequiresAgreementOnTheHostLink(bool request, string answer, bool expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp", process: true, pilot: true);
        await using var client = await lab.Connect(ct);
        await FollowLab.Open(client, ct);
        await lab.Active(1, ct);
        var wire = lab.Hosts.WireOf(lab.Hosts[lab.Name]);
        var sampled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldBackFromService(line => line.Contains("\"through\"") && sampled.TrySetResult(line));
        try
        {
            var end = lab.Ingress.Boundary();
            var pending = NativeHostRead.PageAsync(lab.Route, new(end.Connection, Session, end.Position), null, request, ct);
            var message = JsonNode.Parse(await sampled.Task.WaitAsync(ct))!;
            var page = message["result"]!["_meta"]![NativeHostRead.Key]!.AsObject();
            Assert.AreEqual(request, page.Remove("paceLive"));
            if (answer == "text") page["paceLive"] = "true";
            else if (answer != "missing") page["paceLive"] = answer == "true";
            await wire.LinkEnd.Output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(message.ToJsonString() + "\n"), ct);
            var reply = await pending;
            Assert.AreEqual(expected, reply.Paced);
            Assert.IsFalse(reply.Batch.Gap);
            Assert.AreEqual(end.Position, reply.Batch.Next.Position);
            Assert.IsTrue(reply.GuardsInput && reply.GuardsClose);
        }
        finally { await lab.Hosts.LetGoAsync(); }
        lab.NoJournal();
    }
}

[TestClass]
public sealed class NativeStreamingPacingTests
{
    static NativeIngress Open(out NativeIngress.Cursor a, out NativeIngress.Cursor b, ManualTime clock)
    {
        var stream = new NativeIngress(4096, 8 * NativeIngress.PageBytes) { LiveTime = clock };
        var connection = stream.Boundary().Connection;
        a = new(connection, "a", 0);
        b = new(connection, "b", 0);
        Assert.IsTrue(stream.RememberCreation(a, 0, "{}"));
        Assert.IsTrue(stream.RememberCreation(b, 0, "{}"));
        return stream;
    }

    static NativeSessionUpdate Row(string id, string? owner = null, int bytes = 0) =>
        new(id, owner, new JsonObject
        {
            ["sessionUpdate"] = "agent_message",
            ["messageId"] = "message",
            ["content"] = new string('x', bytes),
        });

    [TestMethod]
    public async Task OnlyTheRequestedOpeningCanSlowTheProducer()
    {
        var clock = new ManualTime();
        var stream = Open(out var a, out var b, clock);
        using var owner = new CancellationTokenSource();
        var plain = new JsonObject
        {
            ["follow"] = true, ["connection"] = a.Connection.ToString("D"), ["position"] = a.Position,
        };
        var first = NativeHostRead.Reply(stream, "a", plain, out var signal, owner.Token);
        Assert.IsNull(first["_meta"]![NativeHostRead.Key]!["paceLive"]);
        var big = Row("a", bytes: NativeIngress.PageBytes);
        var unpaced = stream.AppendAsync(big);
        Assert.IsTrue(unpaced.IsCompletedSuccessfully);
        Assert.IsFalse(await unpaced);
        Assert.IsTrue(await signal!);

        plain["paceLive"] = true;
        var reply = NativeHostRead.Reply(stream, "a", plain, out var changed, owner.Token);
        Assert.IsTrue((bool)reply["_meta"]![NativeHostRead.Key]!["paceLive"]!);
        var start = NativeHostRead.Decode(reply, "a", a)!.Next;
        var sending = stream.AppendAsync(big).AsTask();
        Assert.IsTrue(await changed!);
        Assert.IsFalse(sending.IsCompleted);

        // Another root and another read of the previous page grant no credit.
        Assert.IsFalse(await stream.AppendAsync(Row("b", bytes: NativeIngress.PageBytes)));
        Assert.IsTrue(stream.Follow(b, consumer: owner.Token).Paced);
        Assert.IsFalse(stream.Follow(a, start.Position, owner.Token).Batch.Gap);
        Assert.IsFalse(sending.IsCompleted);

        var pulled = stream.Follow(start, consumer: owner.Token);
        Assert.HasCount(1, pulled.Batch.Updates);
        Assert.IsFalse(await sending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsTrue(stream.CoversInput(start));
        Assert.IsFalse(stream.Unchanged(start));
    }

    [TestMethod]
    public async Task AShortPageReleasesOnlyTheRowsItConsumed()
    {
        var stream = Open(out var a, out var b, new());
        using var owner = new CancellationTokenSource();
        var start = stream.Follow(a, consumer: owner.Token);
        for (int i = 0; i < NativeIngress.PageRows - 1; i++)
        {
            Assert.IsFalse(await stream.AppendAsync(Row("b")));
            var sent = stream.AppendAsync(Row("child", "a"));
            Assert.IsTrue(sent.IsCompletedSuccessfully);
            Assert.IsFalse(await sent);
        }
        var pending = stream.AppendAsync(Row("a")).AsTask();
        Assert.IsFalse(pending.IsCompleted);
        Assert.HasCount(NativeIngress.PageRows - 1, stream.Follow(b).Batch.Updates);
        var small = stream.Follow(start.Batch.Next, through: 2, consumer: owner.Token);
        Assert.HasCount(1, small.Batch.Updates);
        Assert.IsFalse(await pending.WaitAsync(TimeSpan.FromSeconds(5)));

        // The remaining 255 rows still count. Re-reading row one cannot
        // unblock the next writer. The next pull includes the latest row.
        var next = stream.AppendAsync(Row("child", "a")).AsTask();
        Assert.IsFalse(next.IsCompleted);
        Assert.HasCount(1, stream.Follow(a, through: 2, consumer: owner.Token).Batch.Updates);
        Assert.IsFalse(next.IsCompleted);
        Assert.HasCount(NativeIngress.PageRows, stream.Follow(small.Batch.Next, consumer: owner.Token).Batch.Updates);
        Assert.IsFalse(await next.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [DataRow("disconnect")]
    [DataRow("timeout")]
    [DataRow("close")]
    [DataRow("gap")]
    public async Task AStoppedConsumerCannotBlockTheAdapter(string reason)
    {
        var clock = new ManualTime();
        var stream = Open(out var a, out var b, clock);
        using var owner = new CancellationTokenSource();
        Assert.IsTrue(stream.Follow(a, consumer: owner.Token).Paced);
        var big = Row("a", bytes: NativeIngress.PageBytes);
        var pending = stream.AppendAsync(big).AsTask();
        Assert.IsFalse(pending.IsCompleted);
        switch (reason)
        {
            case "disconnect": owner.Cancel(); break;
            case "timeout": clock.Advance(TimeSpan.FromSeconds(1)); break;
            case "close": stream.Forget("a"); break;
            case "gap": stream.Append(Row("a", bytes: 8 * NativeIngress.PageBytes)); break;
        }
        Assert.IsFalse(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        var second = stream.AppendAsync(big);
        Assert.IsTrue(second.IsCompletedSuccessfully);
        Assert.IsFalse(await second);
        Assert.AreEqual(reason is "gap" or "close", stream.Follow(a).Batch.Gap);
        Assert.AreEqual(reason == "gap", stream.Follow(b).Batch.Gap);
    }

    [TestMethod]
    public async Task LosingAnEarlierConnectionCannotReleaseTheNewOne()
    {
        var stream = Open(out var a, out _, new());
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        Assert.IsTrue(stream.Follow(a, consumer: first.Token).Paced);
        var big = Row("a", bytes: NativeIngress.PageBytes);
        var old = stream.AppendAsync(big).AsTask();
        Assert.IsFalse(old.IsCompleted);
        var next = stream.Follow(a, consumer: second.Token);
        Assert.IsTrue(next.Paced);
        Assert.IsFalse(await old.WaitAsync(TimeSpan.FromSeconds(5)));

        var current = stream.AppendAsync(big).AsTask();
        first.Cancel();
        Assert.IsFalse(stream.Follow(a, consumer: first.Token).Paced);
        Assert.IsFalse(current.IsCompleted);
        Assert.HasCount(1, stream.Follow(next.Batch.Next, consumer: second.Token).Batch.Updates);
        Assert.IsFalse(await current.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
