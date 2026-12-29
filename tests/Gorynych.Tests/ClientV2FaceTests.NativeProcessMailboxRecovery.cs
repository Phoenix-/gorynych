using System.Text.Json.Nodes;
using Gorynych.Acp.JsonRpc;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    const string MailMachine = "test-station";
    static string MailDb() => TestDirs.StoragePath(Path.Combine(TestDirs.New(), "mailbox.json"));
    static NativeMailAddress MailTo(string agent, string root) => new(MailMachine, agent, root);

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", true)]
    [DataRow("claude-acp", true)]
    [DataRow("codex-acp", false)]
    [DataRow("claude-acp", false)]
    public async Task NativeProcessMailboxReopensOnlyAnUnstartedHead(string name, bool keepHost)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var path = MailDb();
        var route = new NativeMailRoute(MailTo(name, sample.Second), MailTo(name, sample.First));
        var reverse = new NativeMailRoute(route.Target, route.Sender);
        var text = "mail across restart " + Guid.NewGuid().ToString("N");
        var before = new MailboxStore(path);
        var letter = route.Accept(before, "outbound", text);
        var sequence = (long)letter["sequence"]!;
        var later = route.Accept(before, "later", text);
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, false, ct))
        await using (var old = await Reader(before, route))
        {
            await user.Resume(sample.First, ct);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.IsFalse(old.Approve("later", (long)later["sequence"]!));
            Assert.IsTrue(old.Approve("outbound", sequence));
            if (keepHost) await lab.CrashServiceAsync();
            else await lab.StopAsync(false);
            await LinkHarness.Until(() => old.Disconnected, "old queue reader disconnected").WaitAsync(ct);
            await lab.StartAsync(PilotMode, ct);
            Assert.IsNull(await old.SubmitHeadAsync(ct));
        }
        Assert.IsEmpty(lab.Calls("session/prompt"));
        var current = new MailboxStore(path);
        Assert.IsNull(current.Find("outbound")!["started"]);
        MailboxStore.AcpClaim sent;
        await using (var user = await lab.ClientAsync(PilotMode, true, ct))
        await using (var fresh = await Reader(current, route))
        await using (var competitor = await Reader(current, route))
        {
            await user.Resume(sample.First, ct);
            await lab.CheckHostAsync(user, keepHost ? 1 : 2, ct);
            Assert.IsNull(await fresh.SubmitHeadAsync(ct));
            Assert.IsTrue(fresh.Approve("outbound", sequence));
            Assert.IsTrue(competitor.Approve("outbound", sequence));
            var race = await Task.WhenAll(Task.Run(() => fresh.SubmitHeadAsync(ct), ct),
                Task.Run(() => competitor.SubmitHeadAsync(ct), ct));
            sent = race.OfType<MailboxStore.AcpClaim>().Single();
            Assert.AreEqual("outbound", sent.Id);
            await PilotWait(user, sample.First, "Amber reply 2", ct);
            Assert.IsFalse(fresh.Approve("later", (long)later["sequence"]!));
            Assert.IsNull(await competitor.SubmitHeadAsync(ct));
            CheckCalls(1);
            // Leave observation pending across a full process replacement.
            Assert.AreEqual("input-2", (string?)current.Find(sent.Id)!["acpSubmission"]!["messageId"]);
        }
        await lab.StopAsync(false);

        lab.PilotWriters = [sample.Second];
        lab.PilotViewers = [sample.First, sample.Watch];
        await lab.StartAsync(PilotMode, ct);
        var after = new MailboxStore(path);
        await using (var readOnly = await Reader(after, route))
        await using (var writer = await Reader(after, reverse))
        {
            Assert.IsFalse(readOnly.Approve(sent.Id, sent.Sequence));
            Assert.IsFalse(writer.Confirm(sent.Id));
            Assert.IsTrue(readOnly.Confirm(sent.Id));
            Assert.IsFalse(readOnly.Approve("later", (long)later["sequence"]!));
            Assert.IsNull(await readOnly.SubmitHeadAsync(ct));
            CheckCalls(1);

            var reply = reverse.Accept(after, "return", text, sent.Id);
            Assert.IsTrue(writer.Approve("return", (long)reply["sequence"]!));
            var returned = await writer.SubmitHeadAsync(ct);
            Assert.IsNotNull(returned);
            Assert.AreNotEqual(sent.Key, returned.Key);
            Assert.IsFalse(readOnly.Confirm("return"));
            await LinkHarness.Until(() => writer.Confirm("return"), "reply observed on its own route").WaitAsync(ct);
            Assert.AreEqual("input-2", (string?)after.Find("return")!["acpSubmission"]!["messageId"]);
            Assert.IsFalse(writer.Confirm(sent.Id));
            CheckCalls(2);
            var bodies = lab.Calls("session/prompt").Select(p => (string)p["params"]!["prompt"]![0]!["text"]!).ToArray();
            CollectionAssert.AreEqual(new[] { route.Envelope(letter), reverse.Envelope(reply) }, bodies);
        }
        await lab.StopAsync(false);
        var final = new MailboxStore(path);
        Assert.AreEqual("later", (string?)final.Read(route.Target.Participant, 0, 5, true).Single()["id"]);
        Assert.IsNull(final.Find("later")!["started"]);
        Assert.IsEmpty(final.Read(route.Sender.Participant, 0, 5, true));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk(text, sent.Key);

        Task<NativeMailboxOpening> Reader(MailboxStore store, NativeMailRoute via) =>
            NativeMailboxOpening.OpenAsync(store, via, MailMachine, lab.Pipe, ct);

        void CheckCalls(int count)
        {
            var calls = lab.Calls("session/prompt");
            Assert.HasCount(count, calls);
            Assert.AreEqual(sample.First, (string?)calls[0]["params"]!["sessionId"]);
            if (count > 1) Assert.AreEqual(sample.Second, (string?)calls[1]["params"]!["sessionId"]);
            foreach (var frame in calls)
            {
                Assert.IsFalse(frame["params"]!.AsObject().ContainsKey("idempotencyKey"));
                Assert.IsFalse(frame.ToJsonString().Contains(sent.Key, StringComparison.Ordinal));
            }
        }
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessMailboxRejectsRelocationAndReaderRights(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var path = MailDb();
        var target = MailTo(name, sample.First);
        var sender = MailTo(name, sample.Second);
        var route = new NativeMailRoute(sender, target);
        var viewer = new NativeMailRoute(sender, MailTo(name, sample.Watch));
        var other = name == "claude-acp" ? "codex-acp" : "claude-acp";
        var first = new MailboxStore(path);
        var queued = route.Accept(first, "queued", PilotText);
        var seq = (long)queued["sequence"]!;
        var locked = viewer.Accept(first, "locked", PilotText);
        var after = new MailboxStore(path);
        await lab.StartAsync(PilotMode, ct);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            NativeMailboxOpening.OpenAsync(after, route, "somewhere-else", lab.Pipe, ct));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Read(route with { Target = target with { Agent = other } }));
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => Read(route with { Target = target with { Root = sample.Outside } }));
        await using (var watch = await Read(viewer))
        {
            Assert.IsFalse(watch.Approve("locked", (long)locked["sequence"]!));
            Assert.IsNull(await watch.SubmitHeadAsync(ct));
        }

        foreach (var moved in new[]
        {
            route with { Sender = sender with { Agent = other } },
            route with { Target = target with { Root = sample.Second }, Sender = target },
            new NativeMailRoute(sender with { Machine = "moved" }, target with { Machine = "moved" }),
        })
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => moved.Accept(after, "queued", PilotText));
            await using var reader = await NativeMailboxOpening.OpenAsync(after, moved, moved.Target.Machine, lab.Pipe, ct);
            Assert.IsFalse(reader.Approve("queued", seq));
            Assert.IsNull(await reader.SubmitHeadAsync(ct));
        }
        await using (var local = await Read(route))
        {
            Assert.IsFalse(local.Approve("queued", seq + 1));
            Assert.IsTrue(local.Approve("queued", seq));
            local.Withdraw();
            Assert.IsNull(await local.SubmitHeadAsync(ct));
            Assert.IsFalse(local.Approve("queued", seq));
        }
        await lab.StopAsync(false);
        Assert.IsEmpty(lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        foreach (var id in new[] { "queued", "locked" }) Assert.IsNull(new MailboxStore(path).Find(id)!["started"]);
        lab.CheckDisk(PilotText);

        Task<NativeMailboxOpening> Read(NativeMailRoute candidate) =>
            NativeMailboxOpening.OpenAsync(after, candidate, MailMachine, lab.Pipe, ct);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp", "policy")]
    [DataRow("claude-acp", "policy")]
    [DataRow("codex-acp", "human")]
    [DataRow("claude-acp", "human")]
    [DataRow("codex-acp", "lost-reply")]
    [DataRow("claude-acp", "lost-reply")]
    public async Task NativeProcessMailboxChecksTheLastWriteBoundary(string name, string stop)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var route = new NativeMailRoute(MailTo(name, sample.Second), MailTo(name, sample.First));
        var path = MailDb();
        var store = new MailboxStore(path);
        var row = route.Accept(store, "pending", "lost on the way back");
        var seq = (long)row["sequence"]!;
        await lab.StartAsync(PilotMode, ct);
        await using (var user = await lab.ClientAsync(PilotMode, false, ct))
        await using (var reader = await NativeMailboxOpening.OpenAsync(store, route, MailMachine, lab.Pipe, ct))
        {
            await user.Resume(sample.First, ct);
            await lab.CheckHostAsync(user, 1, ct);
            Assert.IsTrue(reader.Approve("pending", seq));
            if (stop == "lost-reply")
            {
                // Insertion and delivery of the response to the client have
                // succeeded, but the client fails to persist the response.
                int writes = 0;
                store.SqliteForTests.BeforeCommitForTests = () =>
                {
                    if (++writes == 2) throw new IOException("lost reply write");
                };
                await Assert.ThrowsExactlyAsync<IOException>(() => reader.SubmitHeadAsync(ct));
                await PilotWait(user, sample.First, "Amber reply 2", ct);
                Assert.AreEqual(2, writes);
            }
            else
            {
                using var release = new ManualResetEventSlim();
                var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                store.SqliteForTests.AfterCommitForTests = () =>
                {
                    stored.TrySetResult();
                    if (!release.Wait(TimeSpan.FromSeconds(30), ct)) throw new TimeoutException("held claim");
                };
                var submit = Task.Run(() => reader.SubmitHeadAsync(ct), ct);
                try
                {
                    await stored.Task.WaitAsync(ct);
                    Assert.IsEmpty(lab.Calls("session/prompt"));
                    if (stop == "policy") reader.Withdraw();
                    else
                    {
                        // A person is free to paste a byte-for-byte copy.
                        var answer = await user.Rpc.SendRequestAsync("session/prompt", new JsonObject
                        {
                            ["sessionId"] = sample.First,
                            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = route.Envelope(row) }),
                        }, ct);
                        Assert.AreEqual("input-2", (string?)answer!["messageId"]);
                        await PilotWait(user, sample.First, "Amber reply 2", ct);
                        await LinkHarness.Until(() => reader.Withdrawn, "new input invalidated the permission").WaitAsync(ct);
                    }
                }
                finally { release.Set(); }
                var denied = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => submit);
                Assert.AreEqual(JsonRpcException.InvalidRequest, denied.Code);
            }
            Assert.IsFalse(reader.Confirm("pending"));
        }
        await lab.StopAsync(false);
        var reopened = new MailboxStore(path);
        var saved = reopened.Find("pending")!;
        var claim = MailboxStore.AcpClaimOf(saved)!;
        Assert.IsNotNull(claim);
        Assert.IsNull(saved["acpSubmission"]!["messageId"]);
        await lab.StartAsync(PilotMode, ct);
        await using (var online = await NativeMailboxOpening.OpenAsync(reopened, route, MailMachine, lab.Pipe, ct))
        {
            Assert.IsFalse(online.Approve("pending", seq));
            Assert.IsNull(await online.SubmitHeadAsync(ct));
            Assert.IsFalse(online.Confirm("pending"));
            Assert.IsTrue(reopened.InterruptAcpClaimForTests(claim));
            Assert.IsFalse(reopened.InterruptAcpClaimForTests(claim));
        }
        await lab.StopAsync(false);
        var final = new MailboxStore(path);
        Assert.IsTrue((bool)final.Find("pending")!["handoffUncertain"]!);
        Assert.HasCount(1, final.Read(route.Sender.Participant, 0, 5, true));
        Assert.HasCount(stop == "policy" ? 0 : 1, lab.Calls("session/prompt"));
        Assert.IsEmpty(lab.Calls("session/cancel"));
        lab.CheckDisk("lost on the way back", claim.Key);
    }

    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public async Task NativeProcessMailboxRequiresFreshAuthorityAfterBusyOrStaleStore(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = limit.Token;
        var sample = new PilotCase();
        await using var lab = sample.Prepare(name);
        var route = new NativeMailRoute(MailTo(name, sample.Second), MailTo(name, sample.First));
        var path = MailDb();
        var stale = new MailboxStore(path);
        var entry = route.Accept(stale, "pending", "not the human input");
        var sequence = (long)entry["sequence"]!;
        await lab.StartAsync(PilotMode, ct);
        await using var human = await lab.ClientAsync(PilotMode, false, ct);
        await human.Resume(sample.First, ct);
        await lab.CheckHostAsync(human, 1, ct);
        await using (var old = await Open(stale))
        {
            Assert.IsTrue(old.Approve("pending", sequence));
            route.Accept(new MailboxStore(path), "queued-behind", PilotText);
            var conflict = await Assert.ThrowsExactlyAsync<IOException>(() => old.SubmitHeadAsync(ct));
            Assert.IsInstanceOfType<InvalidOperationException>(conflict.InnerException);
            StringAssert.Contains(conflict.InnerException.Message, "outside this store");
        }
        Assert.IsEmpty(lab.Calls("session/prompt"));
        var current = new MailboxStore(path);
        Assert.IsNull(current.Find("pending")!["started"]);
        await using (var idle = await Open(current))
        {
            Assert.IsTrue(idle.Approve("pending", sequence));
            File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), sample.First);
            Assert.AreEqual("input-2", await PilotSend(human, sample.First, ct));
            await LinkHarness.Until(() => idle.Withdrawn, "human started").WaitAsync(ct);
            await using var busy = await Open(current);
            Assert.IsFalse(busy.Approve("pending", sequence));
            await human.Rpc.SendNotificationAsync("session/cancel", new JsonObject { ["sessionId"] = sample.First });
            await LinkHarness.Until(() => human.Rows.Any(row => (string?)row["stopReason"] == "cancelled"),
                "human ended").WaitAsync(ct);
            Assert.IsFalse(busy.Approve("pending", sequence));
            Assert.IsNull(await idle.SubmitHeadAsync(ct));
            Assert.IsNull(await busy.SubmitHeadAsync(ct));
        }
        Assert.HasCount(1, lab.Calls("session/prompt"));
        Assert.HasCount(1, lab.Calls("session/cancel"));
        Assert.IsNull(current.Find("pending")!["started"]);
        File.WriteAllText(Path.Combine(sample.Home, "await-cancel"), sample.Second);
        await using (var fresh = await Open(current))
        {
            Assert.IsTrue(fresh.Approve("pending", sequence));
            Assert.IsNotNull(await fresh.SubmitHeadAsync(ct));
            await PilotWait(human, sample.First, "Amber reply 3", ct);
            await LinkHarness.Until(() => fresh.Confirm("pending"), "freshly authorized insertion").WaitAsync(ct);
        }
        await lab.StopAsync(false);
        var inputs = lab.Calls("session/prompt").Select(p => (string)p["params"]!["prompt"]![0]!["text"]!).ToArray();
        CollectionAssert.AreEqual(new[] { PilotText, route.Envelope(entry) }, inputs);
        Assert.IsNull(new MailboxStore(path).Find("queued-behind")!["started"]);
        lab.CheckDisk("not the human input");

        Task<NativeMailboxOpening> Open(MailboxStore store) =>
            NativeMailboxOpening.OpenAsync(store, route, MailMachine, lab.Pipe, ct);
    }
}
