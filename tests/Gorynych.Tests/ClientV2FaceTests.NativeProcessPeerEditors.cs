using System.Text.Json.Nodes;
using Gorynych.Acp.Hosting;
using Gorynych.Service;

namespace Gorynych.Tests;

public sealed partial class ClientV2FaceTests
{
    [TestMethod, DoNotParallelize]
    [DataRow("codex-acp")]
    [DataRow("claude-acp")]
    public Task NativeProcessPeersWithEditorBridges(string parent) => RunNativePeersAsync(parent, editors: true);

    // Keep an independent stdio client for each session. Attach only after
    // the initial send so the creator is already live and has an idle state.
    // The test supervisor, never an editor, releases the two queue entries.
    sealed class PeerEditor : IAsyncDisposable
    {
        readonly ProcessReader bridge;
        readonly string root;
        readonly int liveStart;
        readonly int referenceStart;

        PeerEditor(ProcessReader bridge, string root, int referenceStart)
        {
            this.bridge = bridge;
            this.root = root;
            this.referenceStart = referenceStart;
            liveStart = bridge.Routed.Count;
        }

        internal static async Task<PeerEditor> JoinAsync(ProcessLab lab, string mode, string root,
            ProcessReader reference, CancellationToken ct)
        {
            var client = await lab.ClientAsync(mode, bridge: true, ct, requests: false);
            try
            {
                var response = await client.Rpc.SendRequestAsync("session/list", new JsonObject(), ct);
                var listed = response!["sessions"]!.AsArray();
                Assert.HasCount(1, listed);
                Assert.AreEqual(root, (string?)listed[0]?["sessionId"]);
                Assert.IsNull(response["nextCursor"]);
                var opened = await client.Rpc.SendRequestAsync("session/resume", new JsonObject
                {
                    ["sessionId"] = root, ["cwd"] = lab.Workspace,
                    ["replayFrom"] = new JsonObject { ["type"] = "start" },
                }, ct);
                Assert.AreEqual(root, (string?)opened!["sessionId"]);
                if (mode == "read")
                    Assert.AreEqual("read-only", (string?)opened["_meta"]?[GorynychProtocol.MetaInteractivity]);
                var reader = new PeerEditor(client, root, reference.Routed.Count);
                reader.Check(reference);
                return reader;
            }
            catch { await client.DisposeAsync(); throw; }
        }

        internal async Task CheckTurnAsync(ProcessReader reference, CancellationToken ct)
        {
            await LinkHarness.Until(() => bridge.Rows.Skip(liveStart).Any(TurnEnd),
                "editor bridge saw the new terminal", 20000).WaitAsync(ct);
            Check(reference);
            Assert.AreEqual(1, bridge.Rows.Skip(liveStart).Count(TurnEnd));
        }

        void Check(ProcessReader reference)
        {
            Assert.IsFalse(bridge.Rpc.IsClosed);
            Assert.IsTrue(bridge.Routed.All(r => r.Address == root));
            Assert.AreEqual(1, bridge.Rows.Count(r => (string?)r["sessionUpdate"] == "replay_complete"));
            CollectionAssert.AreEqual(NativeMessages(reference.Rows, trim: false), NativeMessages(bridge.Rows, trim: false));
            // Comparing patches as well catches a second copy of the same
            // message that a reducer keyed by messageId would hide.
            static bool InHistory(JsonObject r) => (string?)r["sessionUpdate"] is "user_message" or
                "user_message_chunk" or "agent_message" or "agent_message_chunk" or "tool_call_update" or
                "tool_call_content_chunk";

            // A live first chunk needs an empty header in a joining
            // reader's replay. After the marker the stream is literal.
            IEnumerable<JsonObject> Expected()
            {
                var content = new HashSet<(string, string)>();
                foreach (var row in reference.Rows.Take(referenceStart).Where(InHistory))
                {
                    var kind = (string)row["sessionUpdate"]!;
                    var field = kind.StartsWith("tool_", StringComparison.Ordinal) ? "toolCallId" : "messageId";
                    var id = (string)row[field]!;
                    var header = kind switch
                    {
                        "user_message_chunk" => "user_message",
                        "agent_message_chunk" => "agent_message",
                        "tool_call_content_chunk" => "tool_call_update",
                        _ => kind,
                    };
                    if (row.ContainsKey("content") && content.Add((header, id)) && kind != header)
                        yield return new JsonObject { ["sessionUpdate"] = header, [field] = id, ["content"] = new JsonArray() };
                    yield return row;
                }
                foreach (var row in reference.Rows.Skip(referenceStart).Where(InHistory)) yield return row;
            }
            var expected = Expected().ToArray();
            var actual = bridge.Rows.Where(InHistory).ToArray();
            Assert.AreEqual(expected.Length, actual.Length);
            for (var i = 0; i < expected.Length; i++)
                Assert.IsTrue(JsonNode.DeepEquals(expected[i], actual[i]), $"Different editor history at {i}.");
        }

        Task? disconnected;
        public ValueTask DisposeAsync() => new(disconnected ??= bridge.DisposeAsync().AsTask());

        internal static async Task AssertStoppedAsync(ProcessLab lab, CancellationToken ct)
        {
            if (await ServicePipe.ConnectAsync(lab.Pipe, TimeSpan.FromMilliseconds(400), ct) is { } stray)
            {
                stray.Dispose();
                await AcpBridge.ShutdownAsync(lab.Pipe);
                Assert.Fail("A bridge restarted the isolated test service during shutdown.");
            }
            var starts = Directory.EnumerateFiles(Path.Combine(lab.Data, "logs"), "service-*.log")
                .SelectMany(File.ReadLines).Count(line => line.Contains(" starting, pid ", StringComparison.Ordinal)
                    && line.Contains($", pipe {lab.Pipe}, data ", StringComparison.Ordinal));
            Assert.AreEqual(1, starts, "Expected exactly one service generation per editor test pipe.");
        }
    }

    // Only the opt-in probe publishes connection details to its private
    // test directory. Do not copy launch tokens or a service environment.
    sealed class PeerWindows
    {
        readonly string folder;

        PeerWindows(Guid run) =>
            folder = Path.Combine(Path.GetTempPath(), "gorynych-tests", run.ToString("N"));

        internal static PeerWindows? Requested(string parent)
        {
            var run = Environment.GetEnvironmentVariable("GORYNYCH_TEST_PEER_WINDOWS");
            if (string.IsNullOrEmpty(run) || Environment.GetEnvironmentVariable("GORYNYCH_TEST_PEER_PARENT") != parent)
                return null;
            var windows = new PeerWindows(Guid.ParseExact(run, "N"));
            if (!OperatingSystem.IsWindows() || Directory.EnumerateFileSystemEntries(windows.folder).Any())
                throw new InvalidOperationException("Expected a fresh Windows probe folder.");
            return windows;
        }

        internal string Workspace => Directory.CreateDirectory(Path.Combine(folder, "workspace")).FullName;

        internal void Describe(string stage, string role, string agent, ProcessLab lab, string root)
        {
            var record = new JsonObject
            {
                ["agent"] = agent, ["root"] = root, ["pipe"] = lab.Pipe,
                ["fixture"] = Directory.GetParent(lab.Data)!.Name, ["workspace"] = lab.Workspace,
            };
            var path = Path.Combine(folder, $"{stage}-{role}.json");
            File.WriteAllText(path + ".tmp", record.ToJsonString());
            File.Move(path + ".tmp", path);
        }

        // If a test fails between its two checkpoints, ask the external
        // observers to release their bridges before ProcessLab shuts down.
        internal sealed class Lifetime(PeerWindows windows, string stage) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                string Marker(string suffix) => Path.Combine(windows.folder, stage + suffix);
                if (!File.Exists(Marker(".active"))) return;
                File.Open(Marker(".stop"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite).Dispose();
                bool Stopped(string role) =>
                    !File.Exists(Marker("-" + role + ".jsonl")) || File.Exists(Marker("-" + role + ".closed"));
                await LinkHarness.Until(() => Stopped("parent") && Stopped("child"),
                    "external editor bridges detached", 15000);
            }
        }

        internal async Task PauseAsync(string stage, string checkpoint, CancellationToken ct)
        {
            var file = Path.Combine(folder, $"{stage}-{checkpoint}");
            File.Open(file + ".ready", FileMode.CreateNew).Dispose();
            while (!File.Exists(file + ".continue"))
            {
                if (File.Exists(Path.Combine(folder, "abort"))) throw new IOException("Editor probe stopped.");
                await Task.Delay(100, ct);
            }
        }
    }
}
