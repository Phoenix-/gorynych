using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("requires_action", false)]
    [DataRow("requires_action", true)]
    [DataRow("background", false)]
    [DataRow("background", true)]
    public async Task NativeProcessAutomaticPeersAcceptQueueDuringAQuestionOrBackground(string phase, bool reversed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = limit.Token;
        var exe = Environment.GetEnvironmentVariable("GORYNYCH_TEST_NATIVE_EXE") ?? BridgeTests.ServiceExe();
        await using var coordinator = NativeCoordinator.Start(new(exe, TestDirs.New()));
        const string first = "first", second = "second";
        using var a = coordinator.Offer(reversed ? "claude-acp" : "codex-acp", first)!;
        using var b = coordinator.Offer(reversed ? "codex-acp" : "claude-acp", second)!;
        await using var source = new IsolatedTools(a.Server.Args[2], a.Server.Args[4]);
        await using var recipient = new IsolatedTools(b.Server.Args[2], b.Server.Args[4]);
        await Task.WhenAll(source.InitializeAsync(ct), recipient.InitializeAsync(ct));
        var writes = new ConcurrentQueue<NativePeerInput>();
        static JsonObject Status(string state = "idle") => new()
        {
            ["sessionUpdate"] = "state_update",
            ["state"] = state == "background" ? "idle" : state,
            ["background"] = state == "background" ? new JsonArray("still working") : new JsonArray(),
        };
        void Prepare(INativePeerOpening opening, string root)
        {
            opening.Observe(Status(phase), false);
            Assert.IsTrue(opening.Publish(root, TestDirs.New(), null, supportsSteer: true, (input, _) =>
            {
                if (!input.TryCommit()) return Task.FromResult<string?>(null);
                writes.Enqueue(input);
                var id = Guid.NewGuid().ToString("N");
                opening.Observe(new JsonObject
                {
                    ["sessionUpdate"] = "user_message_chunk", ["messageId"] = id,
                    ["content"] = new JsonObject { ["type"] = "text", ["text"] = input.Text },
                }, false);
                opening.Observe(Status("running"), false);
                return Task.FromResult<string?>(id);
            }));
        }
        Prepare(a, first);
        Prepare(b, second);
        await source.CallAsync(false, second, "not a live turn", true, ct, denied: true);
        var mail = (await source.CallAsync(false, second, "first message", false, ct))!;
        Assert.AreEqual(1, coordinator.Status().Pending);
        Assert.IsEmpty(writes);
        b.Observe(Status(), false);
        while (coordinator.Status().InFlight != 0) await Task.Delay(10, ct);
        Assert.AreEqual(1, writes.Count);
        await recipient.CallAsync(true, mail, "no steer", true, ct, denied: true);
        await recipient.CallAsync(true, mail, "first reply", false, ct);
        Assert.AreEqual(1, coordinator.Status().Pending);
        Assert.AreEqual(1, writes.Count);
        a.Observe(Status(), false);
        while (coordinator.Status().InFlight != 0) await Task.Delay(10, ct);
        Assert.AreEqual(0, coordinator.Status().Uncertain);
        Assert.AreEqual(2, writes.Count);
        Assert.IsTrue(writes.All(w => !w.Steer));
        StringAssert.Contains(writes.Last().Text, "reply_to " + mail);
    }
}
