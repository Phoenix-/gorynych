using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service.Hosts;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow("claude-acp", false, "idle")]
    [DataRow("claude-acp", true, "idle")]
    [DataRow("codex-acp", false, "idle")]
    [DataRow("codex-acp", true, "idle")]
    [DataRow("claude-acp", false, "explicit")]
    [DataRow("claude-acp", true, "explicit")]
    [DataRow("codex-acp", false, "explicit")]
    [DataRow("codex-acp", true, "explicit")]
    [DataRow("claude-acp", false, "next")]
    [DataRow("claude-acp", true, "next")]
    [DataRow("codex-acp", false, "next")]
    [DataRow("codex-acp", true, "next")]
    public async Task NativePilotSteerCloseWhileTheHostStillOwesTheTerminalReply(string name, bool catalog, string action)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(name, process: true, pilot: !catalog, catalog: catalog) { Steer = true };
        await using var writer = await lab.Connect(ct);
        await using var reader = await lab.Connect(ct);
        await lab.Create(writer, ct);
        await lab.Active(1, ct);
        lab.Answer = async (_, _) =>
        {
            await lab.State("running");
            await lab.Message("user_message", "original", "start");
            return new JsonObject { ["messageId"] = "original" };
        };
        var accepted = await writer.Rpc.SendRequestAsync("session/prompt", Prompt("start"), ct);
        Assert.AreEqual("original", (string?)accepted?["messageId"]);
        await LinkHarness.Until(() => writer.Rows.Any(r => (string?)r["state"] == "running"), "running").WaitAsync(ct);
        await FollowLab.Open(reader, ct);
        await lab.Active(2, ct);
        EchoPilotCorrection(lab);
        var edited = await writer.Rpc.SendRequestAsync(GorynychProtocol.MethodSteering, PilotSteer(Session), ct);
        Assert.AreEqual("injected", (string?)edited?["outcome"]);

        // The stream and the original prompt's private RPC have separate completion paths.
        var wire = lab.Hosts.WireOf(lab.Hosts[name]);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.HoldBackFromService(line => line.Contains("\"stopReason\"") &&
            JsonNode.Parse(line)?["result"]?["stopReason"] is not null && held.TrySetResult());
        var cancels = new ConcurrentQueue<(string? Root, string? Origin)>();
        Task close;
        try
        {
            await lab.State("idle");
            await held.Task.WaitAsync(ct);
            await LinkHarness.Until(() => writer.Rows.Any(TurnEnd) && reader.Rows.Any(TurnEnd),
                "both readers saw the end").WaitAsync(ct);
            if (action == "next")
            {
                await lab.State("running");
                await LinkHarness.Until(() => lab.Feed.HasNativeWork, "new foreground").WaitAsync(ct);
            }
            // Close refreshes before deciding on an implicit cancel and then reads
            // again before waiting for the original turn to drain. Keep the host
            // reply in flight for both reads without relying on process timing.
            var quiescing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int reads = 0;
            wire.HoldBackFromLink(line =>
            {
                // JSON-RPC can write the newline delimiter separately.
                if (string.IsNullOrWhiteSpace(line)) return false;
                var frame = JsonNode.Parse(line);
                var parameters = frame?["params"];
                if ((string?)frame?["method"] == "session/cancel")
                    cancels.Enqueue(((string?)parameters?["sessionId"], (string?)parameters?["_meta"]?["gorynych/cancelOrigin"]));
                if (parameters?["_meta"]?[NativeHostRead.Key] is JsonObject page &&
                    (string?)page["root"] == Session && (bool?)page["follow"] == true && Interlocked.Increment(ref reads) == 2)
                    quiescing.TrySetResult();
                return false;
            });
            if (action == "explicit")
            {
                await writer.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = Session });
                await LinkHarness.Until(() => !cancels.IsEmpty, "client cancel").WaitAsync(ct);
            }
            close = FollowLab.Close(reader, ct);
            await quiescing.Task.WaitAsync(ct);
            Assert.IsFalse(close.IsCompleted);
            Assert.AreEqual(0, lab.Feed.TurnGate.CurrentCount);
            if (action == "next") await lab.State("idle");
        }
        finally { await wire.LetGoToServiceAsync(); }
        await close.WaitAsync(ct);
        await lab.Active(1, ct);
        await FollowLab.Close(writer, ct);
        if (action == "idle") Assert.IsEmpty(cancels);
        else
        {
            Assert.HasCount(1, cancels);
            var (root, origin) = cancels.Single();
            Assert.AreEqual(Session, root);
            Assert.AreEqual(action == "explicit" ? "client" : "service", origin);
        }
        Assert.HasCount(2, lab.Calls);
        lab.NoJournal();
    }
}
