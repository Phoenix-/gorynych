using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Interrupt a claimed Steer before or after its echo reaches the editor.
    // The adapter remains alive. Without a receipt the complete replay alone
    // cannot tie the input ID to the original mailbox attempt.
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", true)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessCatalogIsolatesALostSteerReceiptAcrossServiceExit(string name, bool beforeEcho)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        string a = sample.First, b = sample.Second;
        SetupPair(sample, lab, large: true);
        lab.ConfigureCatalog(peers: true);
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), b);
        File.WriteAllText(Path.Combine(sample.Home, beforeEcho ? "compacting" : "hold-steer-reply"), "");
        await lab.StartAsync(CatalogMode, ct);
        string letter;
        string? visible;
        await using (var observed = new PairObserver(sample.Home))
        await using (var owner = await lab.ClientAsync(CatalogMode, false, ct))
        {
            await owner.Resume(a, ct);
            await owner.Resume(b, ct);
            await lab.CheckHostAsync(owner, 1, ct);
            await PeerStatus(owner, 2, ct);
            await using var sender = PairTools((await observed.Servers.WaitAsync(ct))[a]);
            await sender.InitializeAsync(ct);
            await PilotSend(owner, b, ct, "human opening");
            await LinkHarness.Until(() => PilotRunning(owner, b), "the original turn").WaitAsync(ct);
            try
            {
                letter = (await sender.CallAsync(false, b, "correction with lost receipt", true, ct))!;
                await LinkHarness.Until(() => File.Exists(Path.Combine(sample.Home, "paused")) &&
                    (beforeEcho || PilotAnswers(owner, b).Any(Received)), "adapter holding receipt", 15000).WaitAsync(ct);
                visible = PilotAnswers(owner, b).SingleOrDefault(Received);
                Assert.AreEqual(beforeEcho, visible is null);
                Assert.AreEqual(1, (int?)(await CatalogStatus(owner, ct))["inFlight"]);
                await lab.CrashServiceAsync();
            }
            finally
            {
                File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), "");
                File.WriteAllText(Path.Combine(sample.Home, "release"), "");
            }
        }

        // Wait for the independent adapter to persist its answer even when
        // the first client never saw it. Do not retry an early busy open.
        if (beforeEcho)
            await LinkHarness.Until(() => TestDirs.FakeInputLines(Path.Combine(sample.Home, "pilot-events.jsonl"))
                .Any(line => line.Contains("received ", StringComparison.Ordinal)),
                "adapter finished the original correction", 15000).WaitAsync(ct);
        await lab.StartAsync(CatalogMode, ct);
        await using (var observed = new PairObserver(sample.Home))
        await using (var editor = await lab.ClientAsync(CatalogMode, true, ct))
        await using (var control = await lab.ClientAsync(CatalogMode, false, ct))
        {
            await editor.Resume(a, ct);
            await editor.Resume(b, ct);
            await lab.CheckHostAsync(control, 1, ct);
            await LinkHarness.Until(() => PilotAnswers(editor, b).Any(Received),
                "the original answer in the restored history").WaitAsync(ct);
            var answer = PilotAnswers(editor, b).Single(Received);
            if (visible is not null) Assert.AreEqual(visible, answer);
            var id = answer["received ".Length..];
            var echo = editor.Routed.Single(row => row.Address == b &&
                (string?)row.Update["messageId"] == id && row.Update["content"] is not JsonArray { Count: 0 });
            var content = echo.Update["content"];
            var sent = (string)lab.Calls(GorynychProtocol.MethodSteering).Single()["params"]!["prompt"]![0]!["text"]!;
            StringAssert.Contains(sent, $"message_id {letter}]");
            Assert.AreEqual(sent, (string?)(content is JsonArray ? content[0] : content)?["text"]);

            var pair = await observed.Servers.WaitAsync(ct);
            await using var first = PairTools(pair[a]);
            await using var second = PairTools(pair[b]);
            await first.InitializeAsync(ct);
            await second.InitializeAsync(ct);
            await first.ListPeerAsync(b, ct);
            await second.ListPeerAsync(a, ct);
            await PeerStatus(control, 2, ct, uncertain: 1);

            // Neither a link to the unresolved letter nor a new letter to
            // that address is safe. The opposite queue must remain usable.
            await second.CallAsync(true, letter, "unconfirmed reply", false, ct, denied: true);
            await first.CallAsync(false, b, "must not pass", false, ct, denied: true);
            await second.CallAsync(false, a, "independent reverse message", false, ct);
            await PilotWait(editor, a, "Amber reply 2", ct);
            await PilotSend(editor, b, ct, "independent human input");
            await LinkHarness.Until(() => PilotAnswers(editor, b).Any(s =>
                s.StartsWith("Blue reply ", StringComparison.Ordinal) && s != "Blue reply 1"),
                "ordinary user prompt on the affected root").WaitAsync(ct);
            await PeerStatus(control, 2, ct, uncertain: 1);
            await first.CallAsync(false, b, "still blocked", false, ct, denied: true);
        }
        await lab.StopAsync(restart: false);
        Assert.HasCount(1, lab.Calls(GorynychProtocol.MethodSteering));
        Assert.HasCount(3, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckCatalogFiles();

        static bool Received(string text) => text.StartsWith("received ", StringComparison.Ordinal);
    }
}
