using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Acp.Link;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NativeStreamingReconnectTimesOnlySilenceOnTheRecoveringRoot(bool stall)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await using var lab = new NativeSessionLab(existing: "codex-acp", pilot: true, process: true);
        var clock = new ManualTime();
        var restored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = new LinkHarness(lab.Service, new ResumableLinkOptions
        {
            Time = clock, HandshakeTimeout = TimeSpan.FromSeconds(60), RetryDelays = [TimeSpan.FromMilliseconds(20)],
            InitializeMeta = new JsonObject { [GorynychProtocol.MetaAgent] = lab.Name },
            CountV2ReplayProgress = true,
            Log = message =>
            {
                if (message.StartsWith("connected again; 1 session", StringComparison.Ordinal)) restored.TrySetResult();
            },
        });
        Assert.IsTrue(AcpBridge.LinkOptions(lab.Name, streamReplay: true).CountV2ReplayProgress);
        Assert.IsFalse(AcpBridge.LinkOptions(lab.Name).CountV2ReplayProgress);
        await client.Zed.SendRequestAsync("initialize", JsonNode.Parse(
            """{"protocolVersion":2,"info":{"name":"stream-reader","version":"1"}}"""), ct);
        await client.Zed.SendRequestAsync("session/resume", NativeHistoryCase.Request(Session), ct);
        await lab.Active(1, ct);
        var gate = client.ConnectGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Break();
        await LinkHarness.Until(() => lab.Feed.Clients().Length == 0, "original reader detached").WaitAsync(ct);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lab.History = async () =>
        {
            await start.Task.WaitAsync(ct);
            if (!stall)
                for (int i = 0; i < NativeIngress.PageRows; ++i)
                    await lab.Message("agent_message", "restart-" + i, "text");
            await finish.Task.WaitAsync(ct);
        };
        gate.TrySetResult();
        try
        {
            await LinkHarness.Until(() => lab.Resumes == 2 && clock.Waiting == 1, "internal resume").WaitAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(40));
            start.TrySetResult();
            if (stall)
            {
                // A missing producer must still break the handshake.
                clock.Advance(TimeSpan.FromSeconds(40));
                await LinkHarness.Until(() => client.Connects > 2, "stalled connection replaced").WaitAsync(ct);
                Assert.IsFalse(restored.Task.IsCompleted);
                return;
            }
            await LinkHarness.Until(() =>
            {
                lock (client.Updates) return client.Updates.Any(row => (string?)row["messageId"] == "restart-255");
            }, "page arrived before the original deadline").WaitAsync(ct);
            clock.Advance(TimeSpan.FromSeconds(40));
            await LinkHarness.Until(() => clock.WaitingFor(TimeSpan.FromSeconds(20)) == 1,
                "same root advanced the idle deadline").WaitAsync(ct);
            finish.TrySetResult();
            await restored.Task.WaitAsync(ct);
            await lab.Active(1, ct);
            Assert.AreEqual(2, client.Connects);
            Assert.AreEqual(2, lab.Resumes);
            lock (client.Updates)
            {
                Assert.AreEqual(NativeIngress.PageRows, client.Updates.Count(row => row["messageId"] is not null));
                Assert.AreEqual(1, client.Updates.Count(row => (string?)row["sessionUpdate"] == "replay_complete"));
            }
            Assert.IsEmpty(lab.Calls);
            lab.NoJournal();
        }
        finally
        {
            start.TrySetResult();
            finish.TrySetResult();
        }
    }
}
