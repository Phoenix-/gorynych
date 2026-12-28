using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Adapters.Upstream;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    // Test only. Count submissions on the actual native wire, before any echo filtering.
    sealed class PromptObserver(Stream output, ConcurrentQueue<string> calls, ConcurrentQueue<JsonObject>? inputs = null) : Stream
    {
        readonly MemoryStream frame = new();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            frame.Write(bytes.Span);
            if (frame.Length > 0 && frame.GetBuffer()[frame.Length - 1] == (byte)'\n')
            {
                var request = JsonNode.Parse(frame.GetBuffer().AsSpan(0, (int)frame.Length));
                frame.SetLength(0);
                if (request?["method"] is JsonValue method && method.TryGetValue<string>(out var name))
                {
                    calls.Enqueue(name);
                    if (name == "session/prompt") inputs?.Enqueue(request["params"]!.AsObject());
                }
            }
            await output.WriteAsync(bytes, ct);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => output.Flush();
        public override Task FlushAsync(CancellationToken ct) => output.FlushAsync(ct);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { frame.Dispose(); output.Dispose(); }
            base.Dispose(disposing);
        }
    }

    sealed class LivePromptAdapter(string name, string entry, string cwd, NativeIngress? ingress = null,
        ConcurrentQueue<JsonObject>? inputs = null) : IAgentAdapter
    {
        public string Name => name;
        public string DisplayName => Name;
        public readonly ConcurrentQueue<string> Calls = new();
        public readonly ConcurrentQueue<NativeSessionUpdate> Native = new();
        public readonly ConcurrentQueue<NativePromptBinding> Replies = new();

        public async Task<AgentInstance> StartAsync(CancellationToken ct)
        {
            var native = await new UpstreamAdapter(name, entry, cwd).StartAsync(ct);
            var watched = new AgentInstance(native.Input, new PromptObserver(native.Output, Calls, inputs),
                native.Exited, native.DisposeAsync) { NativeProcessId = native.NativeProcessId };
            return UpstreamV2Adapter.Project(watched, Name, observeNative: Native.Enqueue, observeBinding: Replies.Enqueue,
                ingress: ingress);
        }
    }

    [TestMethod]
    [DataRow("codex-acp", "GORYNYCH_CODEX_DIALOGUE_ENTRY")]
    [DataRow("claude-acp", "GORYNYCH_CLAUDE_PROCESSING_ENTRY")]
    public async Task AdapterPromptLiveTwoClientsAndColdResume(string name, string variable)
    {
        if (Environment.GetEnvironmentVariable("GORYNYCH_LIVE") != "1" ||
            Environment.GetEnvironmentVariable("GORYNYCH_LIVE_PROMPT_ACK") != "1" ||
            Environment.GetEnvironmentVariable(variable) is not { Length: > 0 } entry)
        {
            Assert.Inconclusive($"Requires GORYNYCH_LIVE=1, GORYNYCH_LIVE_PROMPT_ACK=1 and {variable}.");
            return;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var cwd = TestDirs.New();
        var word = "river" + Guid.NewGuid().ToString("N")[..8];
        var text = $"Reply with only {word}. Do not use tools.";
        var ids = new List<string>();
        var root = "";
        for (var pass = 0; pass <= 2; pass++)
        {
            // Each cold open knows only the native session's address and cwd.
            var dir = TestDirs.New();
            var adapter = new LivePromptAdapter(name, Path.GetFullPath(entry), cwd);
            var hosts = new InProcessHosts(_ => adapter);
            await using var service = new Conductor(new ConductorOptions
            {
                DataDirectory = dir, ServiceId = "ack-live", AcpV2 = true, WriteV2JournalRecords = pass != 1,
                Hosts = hosts, HostToken = InProcessHosts.Token,
            }, [adapter]);
            hosts.Service = service;
            await using var first = await ConnectAsync(service, 2, ct, agent: name);
            await using var second = await ConnectAsync(service, 2, ct, agent: name);
            if (pass == 0)
            {
                var create = new JsonObject { ["cwd"] = cwd, ["mcpServers"] = new JsonArray() };
                if (name == "claude-acp") create["_meta"] = JsonNode.Parse("""{"claudeCode":{"options":{"model":"haiku"}}}""");
                var opened = await first.Rpc.SendRequestAsync("session/new", create, ct);
                root = (string)opened!["sessionId"]!;
            }
            else
            {
                service.Store.Update(root, name, record => { record.Cwd = cwd; record.Draft = false; }, durable: true);
                await Resume(first);
            }
            await Resume(second);

            if (pass == 0)
            {
                foreach (var sender in new[] { first, second })
                {
                    var offset = sender.Rows.Count;
                    var reply = await sender.Rpc.SendRequestAsync("session/prompt", Prompt(text, root), ct);
                    var id = (string)reply!["messageId"]!;
                    Assert.DoesNotContain(id, ids);
                    ids.Add(id);
                    await LinkHarness.Until(() => sender.Rows.Skip(offset).Any(r => r["stopReason"] != null),
                        "live prompt end", 90000).WaitAsync(ct);
                    var terminal = sender.Rows.Skip(offset).First(r => r["stopReason"] != null);
                    Assert.AreEqual("end_turn", (string?)terminal["stopReason"], terminal.ToJsonString());
                    var binding = adapter.Replies.Last();
                    Assert.AreEqual(id, binding.NativeMessageId);
                    Assert.IsNull(binding.ServiceMessageId);
                    await LinkHarness.Until(() => !service.Feed(root).ClientTurn, "live turn released").WaitAsync(ct);
                }
            }

            var sourceIds = adapter.Native.Where(n => n.SessionId == root &&
                    (string?)n.Update["sessionUpdate"] is "user_message" or "user_message_chunk")
                .Select(n => (string)n.Update["messageId"]!).Distinct().ToArray();
            CollectionAssert.AreEqual(ids, sourceIds);
            foreach (var reader in new[] { first, second })
            {
                var users = reader.Rows.Where(row => (string?)row["sessionUpdate"] == "user_message_chunk").ToArray();
                CollectionAssert.AreEqual(ids, users.Select(row => (string)row["messageId"]!).ToArray());
                Assert.IsTrue(users.All(row => (string?)row["content"]?["text"] == text));
                var answers = reader.Rows.Where(row => (string?)row["sessionUpdate"] == "agent_message_chunk")
                    .GroupBy(row => (string)row["messageId"]!)
                    .Select(group => string.Concat(group.Select(row => (string?)row["content"]?["text"])).Trim()).ToArray();
                CollectionAssert.AreEqual(new[] { word, word }, answers);
            }
            Assert.AreEqual(pass == 0 ? 2 : 0, adapter.Calls.Count(m => m == "session/prompt"));
            Assert.DoesNotContain("_session/steering", adapter.Calls);
            Console.WriteLine($"{name} pass {pass}: {adapter.Calls.Count(m => m == "session/prompt")} prompts, " +
                $"{ids.Count} distinct IDs matched by both readers, {adapter.Calls.Count(m => m == "session/resume")} native resumes");

            Task Resume(V2Wire wire) => wire.Rpc.SendRequestAsync("session/resume", new JsonObject
            {
                ["sessionId"] = root, ["cwd"] = cwd, ["replayFrom"] = new JsonObject { ["type"] = "start" },
            }, ct);
        }
    }
}
