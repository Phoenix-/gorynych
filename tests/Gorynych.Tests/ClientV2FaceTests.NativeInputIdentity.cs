using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // JsonRpcConnection writes one JSON frame followed by an optional newline.
    // Log method names only. Refuse work before it reaches the cold adapter.
    sealed class ReplayOutput(Stream inner, ConcurrentQueue<string> calls, ConcurrentQueue<string>? permit = null, PromptFault? fault = null) : Stream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            if (data.Length > 1 && JsonNode.Parse(data.Span) is JsonObject frame && frame["method"] is JsonValue method)
            {
                var name = method.GetValue<string>();
                calls.Enqueue(name);
                if (name == GorynychProtocol.MethodSteering || name == "session/prompt" &&
                    (permit is null || !permit.TryDequeue(out var text) ||
                     frame["params"]?["prompt"] is not JsonArray { Count: 1 } prompt ||
                     (string?)prompt[0]?["type"] != "text" || (string?)prompt[0]?["text"] != text))
                    throw new IOException("Unexpected work on cold resume");
                if (name == "session/prompt") fault?.Arm(frame);
            }
            await inner.WriteAsync(data, ct);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [TestMethod]
    public async Task UnkeyedPromptCancelledAfterPublicationKeepsServiceIdWithoutDispatch()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var agent = new TurnAgent("turns");
        await using var service = new Conductor(new ConductorOptions
        {
            DataDirectory = TestDirs.New(), ServiceId = "cancel-before-dispatch", AcpV2 = true
        }, [agent]);
        await using var client = await ConnectAsync(service, 2, ct);
        var created = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionNew,
            new JsonObject { ["cwd"] = Path.GetTempPath() }, ct);
        var root = (string)created!["sessionId"]!;
        var feed = service.Feed(root);
        string id;
        await feed.ForwardGate.WaitAsync(ct);
        try
        {
            var response = await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionPrompt, Prompt("same", root), ct);
            id = (string)response!["messageId"]!;
            await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["sessionUpdate"] == "user_message_chunk"
                && (string?)row["messageId"] == id), "published user input").WaitAsync(ct);
            Assert.IsEmpty(agent.Prompts);
            var epoch = feed.PromptCancelEpoch;
            await client.Rpc.SendNotificationAsync(AcpMethods.Agent.SessionCancel, new JsonObject { ["sessionId"] = root });
            await LinkHarness.Until(() => feed.PromptCancelEpoch != epoch, "cancel before dispatch").WaitAsync(ct);
        }
        finally { feed.ForwardGate.Release(); }

        await LinkHarness.Until(() => client.Rows.Any(row => (string?)row["stopReason"] == "cancelled"),
            "cancelled turn").WaitAsync(ct);
        Assert.IsEmpty(agent.Prompts);
        Assert.AreEqual(id, feed.Journal.CaptureReplay().Events(root).Single(row => row.IsInput).MessageId);
        await using var reader = await ConnectAsync(service, 2, ct);
        await reader.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, HybridRequest(root, Path.GetTempPath()), ct);
        Assert.AreEqual(id, (string?)reader.Rows.Single(row => (string?)row["sessionUpdate"] == "user_message_chunk")["messageId"]);
        Assert.IsEmpty(agent.Prompts);
    }

    sealed class IdentityProbe
    {
        internal readonly ConcurrentQueue<NativePromptBinding> Prompts = new();
        internal NativeSteerId? Native;
        internal string? Steer;
    }

    [TestMethod, TestCategory("Live"), DoNotParallelize]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public async Task NativeInputIdentityLive(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Set GORYNYCH_LIVE and {variable}");
            return;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var dir = TestDirs.New();
        var cwd = TestDirs.New();
        Console.WriteLine($"Identity {name} {dir}");
        var probe = new IdentityProbe();
        var root = await CaptureToolDialogueAsync(name, entry, cwd, dir, Path.Combine(dir, "capture.db"), ct,
            forReplacement: true, steerText: "Reply only done. No tools.", identity: probe);
        var prompts = probe.Prompts.ToArray();
        Assert.HasCount(2, prompts);
        Assert.IsTrue(prompts.All(p => p.SessionId == root));
        if (probe.Native != null)
        {
            Assert.AreEqual(root, probe.Native.SessionId);
            Assert.AreEqual(name, probe.Native.Adapter);
        }
        var services = new[] { prompts[0].ServiceMessageId, probe.Steer, prompts[1].ServiceMessageId };
        var native = new[] { prompts[0].NativeMessageId, probe.Native?.MessageId, prompts[1].NativeMessageId };
        Assert.IsTrue(services.All(id => !string.IsNullOrEmpty(id)));
        CollectionAssert.AllItemsAreUnique(services);
        CollectionAssert.AllItemsAreUnique(native);
        File.WriteAllLines(Path.Combine(dir, "pairs.jsonl"), Enumerable.Range(0, 3).Select(i => new JsonObject
        {
            ["adapter"] = name, ["root"] = root, ["service"] = services[i], ["native"] = native[i],
            ["kind"] = i == 1 ? "steer" : "prompt"
        }.ToJsonString()));
        Console.WriteLine($"Known={native.Count(id => id != null)} same={native.Zip(services).Count(p => p.First == p.Second)}");
        string[]? previous = null;
        for (int pass = 1; pass <= 2; pass++)
        {
            var cold = TestDirs.New();
            var db = Path.Combine(cold, "gorynych.db");
            using (var original = StorageDatabase.OpenReadOnly(Path.Combine(dir, "gorynych.db")))
            using (var target = StorageDatabase.Open(db)) original.BackupDatabase(target);
            new SessionStore(db).Update(root, name, row =>
            {
                row.HostSeen = null;
                row.OtherHostSeen = null;
                row.HostOf = null;
                row.HostSlot = null;
            }, durable: true);
            var receipt = SessionJournal.FileNameFor(root) + ".prompt-receipts.json";
            var dest = Directory.CreateDirectory(Path.Combine(cold, "journal")).FullName;
            File.Copy(Path.Combine(dir, "journal", receipt), Path.Combine(dest, receipt));
            var ingress = new NativeIngress(4096, 8 << 20, trackPublication: true);
            var calls = new ConcurrentQueue<string>();
            var adapter = new DialogueProcess(Path.GetFullPath(entry), cwd, name, ingress, replayCalls: calls);
            var hosts = new InProcessHosts(_ => adapter) { Ingress = ingress };
            try
            {
                await using var service = new Conductor(new ConductorOptions
                {
                    DataDirectory = cold, ServiceId = "cold-identity", AcpV2 = true, Hosts = hosts, HostToken = InProcessHosts.Token
                }, [adapter]);
                hosts.Service = service;
                var feed = service.Feed(root);
                Assert.IsEmpty(feed.Journal.ReadModel());
                await using var client = await ConnectAsync(service, 2, ct, agent: name);
                await client.Rpc.SendRequestAsync(AcpMethods.Agent.SessionResume, HybridRequest(root, cwd), ct);
                await feed.OpenGate.WaitAsync(ct);
                feed.OpenGate.Release();
                var replay = ingress.ReadReplay(root)!;
                File.WriteAllLines(Path.Combine(dir, $"cold-{pass}.jsonl"), replay.History.Select(x => x.Update.ToJsonString()));
                File.WriteAllLines(Path.Combine(dir, $"client-{pass}.jsonl"), client.Rows.Select(x => x.ToJsonString()));
                var users = replay.History.Where(r => (string?)r.Update["sessionUpdate"] == "user_message")
                    .Select(r => (string)r.Update["messageId"]!).ToArray();
                var matches = native.Select(id => id != null && users.Count(u => u == id) == 1).ToArray();
                Console.WriteLine($"pass={pass} users={users.Length} matched={string.Join(",", matches)} receipts=" +
                    feed.Journal.ReadSteerEvidence(new(name, root), replay.History).Count);
                if (name == "codex-acp" && Environment.GetEnvironmentVariable("GORYNYCH_TEST_PROMPT_ID") == "1")
                {
                    Assert.AreEqual(services[0], native[0]);
                    Assert.AreNotEqual(services[1], native[1]);
                    Assert.AreEqual(services[2], native[2]);
                    CollectionAssert.AreEqual(native, users);
                    CollectionAssert.AreEqual(native, client.Rows.Where(r => (string?)r["sessionUpdate"] == "user_message")
                        .Select(r => (string?)r["messageId"]).ToArray());
                }
                if (previous != null) CollectionAssert.AreEqual(previous, users);
                previous = users;
                Assert.AreEqual(1, client.Rows.Count(x => (string?)x["sessionUpdate"] == "replay_complete"));
            }
            finally
            {
                hosts.BreakAll();
                Console.WriteLine($"methods={string.Join(",", calls)}");
            }
            Assert.IsFalse(calls.Any(m => m is "session/prompt" or GorynychProtocol.MethodSteering));
            Assert.AreEqual(1, calls.Count(m => m == "session/resume"));
        }
    }
}
