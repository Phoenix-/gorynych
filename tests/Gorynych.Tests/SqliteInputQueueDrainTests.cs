using System.Diagnostics;
using Gorynych.Service;

namespace Gorynych.Tests;

[TestClass]
public sealed class SqliteInputQueueDrainTests
{
    static readonly InputChat Chat = new("session", "session", "acp-steer-1");
    static readonly InputChat Next = Chat with { Incarnation = "acp-steer-2" };

    [TestMethod]
    public async Task CancellationKeepsTheFenceAndBothDispatchesMustExit()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var first = new SqliteInputQueue(path);
        var second = new SqliteInputQueue(path);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var row = first.Set(Chat, "one", "actor", InputKind.Steering, "body")!;
        var queued = first.Set(Chat, "two", "actor", InputKind.Queued, "next")!;
        using var a = first.EnterDispatch(Chat);
        using var b = second.EnterDispatch(Chat);
        Assert.IsNotNull(a);
        Assert.IsNotNull(b);
        var claim = first.TryClaim(Chat, row.Revision, row.Kind)!.Claim!;
        Assert.IsFalse(first.Retire(Chat));
        Assert.IsTrue(second.BeginDrain(Chat));
        Assert.IsFalse(first.BeginDrain(Chat));
        using var stop = new CancellationTokenSource();
        var wait = second.DrainAsync(Chat, stop.Token);
        Assert.IsFalse(wait.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);

        var cold = new SqliteInputQueue(path);
        Assert.IsTrue(cold.IsClosing(Chat));
        Assert.IsFalse(cold.IsClosing(Next));
        Assert.IsNull(first.EnterDispatch(Chat));
        Assert.IsNull(first.Set(Chat, "late", "actor", row.Kind, "body"));
        Assert.IsNull(first.TryClaim(Chat, queued.Revision, queued.Kind));
        Assert.IsFalse(first.Retire(Chat));
        Assert.IsNotNull(first.Set(Next, "one", "actor", row.Kind, "new"));
        using var unrelated = first.EnterDispatch(Next);
        Assert.IsNotNull(unrelated);
        Assert.IsTrue(first.Handed(Chat, claim.Attempt));
        a.Dispose();
        var resumed = cold.DrainAsync(Chat, limit.Token);
        Assert.IsFalse(resumed.IsCompleted);
        b.Dispose();
        await resumed;
        Assert.AreEqual(Chat, cold.ClosingChats("acp-steer-").Single());
        Assert.IsTrue(second.ProviderConsumed(Chat, claim.Attempt, claim.ServiceMessageId, "proof"));
        Assert.IsTrue(cold.Retire(Chat));
        await second.DrainAsync(Chat, limit.Token);
        Assert.IsTrue(first.IsClosing(Chat));
        Assert.IsEmpty(first.ClosingChats());
        Assert.IsFalse(first.BeginDrain(Chat));
        Assert.AreEqual("new", first.Read(Next).Single().Envelope);
    }

    [TestMethod]
    public async Task ConcurrentOwnersAndLiteralPrefixRecovery()
    {
        var path = Path.Combine(TestDirs.New(), "gorynych.db");
        var owner = new SqliteInputQueue(path);
        var peer = new SqliteInputQueue(path);
        var other = Chat with { Incarnation = "ACP%_other" };
        Assert.IsTrue(peer.BeginDrain(other));
        Assert.IsTrue(owner.BeginDrain(Chat));
        Assert.AreEqual(2, owner.ClosingChats().Count);
        Assert.AreEqual(other, owner.ClosingChats("ACP%_").Single());
        Assert.IsEmpty(owner.ClosingChats("acp%_"));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var start = new ManualResetEventSlim();
        Task<bool> Finish(SqliteInputQueue q) => Task.Run(async () =>
        {
            start.Wait(limit.Token);
            await q.DrainAsync(Chat, limit.Token);
            return q.Retire(Chat);
        });
        var left = Finish(owner);
        var right = Finish(peer);
        start.Set();
        var wins = await Task.WhenAll(left, right);
        Assert.AreNotEqual(wins[0], wins[1]);
        Assert.AreEqual(other, peer.ClosingChats().Single());
    }

    [TestMethod]
    public async Task ProcessDeathReleasesDispatchButNeverReauthorizesItsClaim()
    {
        const string childKey = "GORYNYCH_TEST_HELD_DISPATCH";
        if (Guid.TryParseExact(Environment.GetEnvironmentVariable(childKey), "N", out var id))
        {
            var dir = Path.Combine(Path.GetTempPath(), "gorynych-tests", id.ToString("N"));
            var child = new SqliteInputQueue(Path.Combine(dir, "gorynych.db"));
            using var held = child.EnterDispatch(Chat);
            Assert.IsNotNull(held);
            var row = child.Set(Chat, "one", "actor", InputKind.Steering, "body")!;
            Assert.IsNotNull(child.TryClaim(Chat, row.Revision, row.Kind));
            File.WriteAllText(Path.Combine(dir, "ready"), "");
            await Task.Delay(TimeSpan.FromSeconds(60));
            Assert.Fail("Parent did not terminate the test worker.");
            return;
        }

        var root = TestDirs.New();
        var path = Path.Combine(root, "gorynych.db");
        var parent = new SqliteInputQueue(path);
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, TestDirs.Exe("Gorynych.Tests")),
            ["--filter", $"FullyQualifiedName~{nameof(ProcessDeathReleasesDispatchButNeverReauthorizesItsClaim)}"])
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
        };
        info.Environment[childKey] = Path.GetFileName(root);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var worker = Process.Start(info)!;
        try
        {
            while (!File.Exists(Path.Combine(root, "ready")))
            {
                Assert.IsFalse(worker.HasExited);
                await Task.Delay(20, limit.Token);
            }
            var waiting = parent.DrainAsync(Chat, limit.Token);
            Assert.IsFalse(waiting.IsCompleted);
            Assert.IsFalse(parent.Retire(Chat));
            worker.Kill();
            await worker.WaitForExitAsync(limit.Token);
            await waiting;
            var recovered = new SqliteInputQueue(path);
            var saved = recovered.Read(Chat).Single();
            Assert.AreEqual(InputState.Claimed, saved.State);
            Assert.IsNull(recovered.TryClaim(Chat, saved.Revision, saved.Kind));
            Assert.IsTrue(recovered.Retire(Chat));
        }
        finally
        {
            if (!worker.HasExited) { worker.Kill(); await worker.WaitForExitAsync(); }
        }
    }
}
